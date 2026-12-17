using System.Runtime.InteropServices;

using CalcDb.Foundation;

namespace CalcDb.Values;

/// <summary>Lossless <c>VT_CY</c> projection keeping the exact scaled 64-bit integer (no <c>double</c> loss, T-INT-25).</summary>
public readonly record struct CurrencyProjection(long ScaledUnits)
{
    public decimal ToDecimal() => decimal.FromOACurrency(ScaledUnits);

    public static CurrencyProjection FromDecimal(decimal value) => new(decimal.ToOACurrency(value));

    public OwnedVariant ToOwnedVariant() => OwnedVariant.FromCurrency(ScaledUnits);
}

/// <summary>Lossless <c>VT_DATE</c> projection preserving the exact IEEE-754 64-bit pattern (T-INT-25).</summary>
public readonly record struct OleDateProjection(double RawDouble)
{
    public long Bits => BitConverter.DoubleToInt64Bits(RawDouble);

    public static OleDateProjection FromBits(long bits) => new(BitConverter.Int64BitsToDouble(bits));

    public static OleDateProjection FromDateTime(DateTime value) => new(value.ToOADate());

    public DateTime ToDateTime() => DateTime.FromOADate(RawDouble);

    public OwnedVariant ToOwnedVariant() => OwnedVariant.FromDate(RawDouble);

    public bool Equals(OleDateProjection other) => Bits == other.Bits;

    public override int GetHashCode() => Bits.GetHashCode();
}

/// <summary>Lossless <c>VT_ERROR</c> projection preserving the 32-bit SCODE and <c>DISP_E_PARAMNOTFOUND</c> (T-INT-25).</summary>
public readonly record struct AutomationErrorProjection(int SCode)
{
    public const int MissingSCode = unchecked((int)0x80020004);

    public bool IsMissing => SCode == MissingSCode;

    public static AutomationErrorProjection Missing { get; } = new(MissingSCode);

    public OwnedVariant ToOwnedVariant() => OwnedVariant.FromError(SCode);
}

/// <summary>
/// Lossless <c>VT_BSTR</c> projection preserving null vs allocated empty <c>""</c> vs embedded NUL / lone surrogates /
/// odd byte counts (T-INT-25, T-INT-35/36).
/// </summary>
public sealed class BstrProjection : IEquatable<BstrProjection>
{
    private BstrProjection(bool isNull, byte[] bytes)
    {
        IsNull = isNull;
        Bytes = bytes;
    }

    public bool IsNull { get; }

    public byte[] Bytes { get; }

    public static BstrProjection Null { get; } = new(true, []);

    public static BstrProjection EmptyAllocated { get; } = new(false, []);

    public static BstrProjection FromBytes(ReadOnlySpan<byte> bytes) =>
        bytes.IsEmpty ? EmptyAllocated : new(false, bytes.ToArray());

    public static BstrProjection FromText(ReadOnlySpan<char> text) =>
        text.IsEmpty ? EmptyAllocated : new(false, MemoryMarshal.AsBytes(text).ToArray());

    public string? ToText()
    {
        if (IsNull)
        {
            return null;
        }
        if ((Bytes.Length & 1) != 0)
        {
            throw new InvalidOperationException($"Odd-byte BSTR payload ({Bytes.Length} bytes) cannot be projected losslessly as UTF-16 text.");
        }
        return Bytes.Length == 0 ? string.Empty : new string(MemoryMarshal.Cast<byte, char>(Bytes));
    }

    public OwnedVariant ToOwnedVariant() => IsNull ? OwnedVariant.NullBstr() : OwnedVariant.FromBstrBytes(Bytes);

    public bool Equals(BstrProjection? other) =>
        other is not null && IsNull == other.IsNull && Bytes.AsSpan().SequenceEqual(other.Bytes);

    public override bool Equals(object? obj) => Equals(obj as BstrProjection);

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(IsNull);
        hc.AddBytes(Bytes);
        return hc.ToHashCode();
    }
}

/// <summary>
/// Lossless <c>VT_ARRAY | VT_UI1</c> projection preserving null descriptor vs empty 0-element array vs non-zero lower
/// bound and exact payload bytes (T-INT-25, T-INT-40).
/// </summary>
public sealed unsafe class ByteSafeArrayProjection : IEquatable<ByteSafeArrayProjection>
{
    public ByteSafeArrayProjection(bool isNullDescriptor, int lowerBound, byte[] bytes)
    {
        IsNullDescriptor = isNullDescriptor;
        LowerBound = lowerBound;
        Bytes = bytes;
    }

    public bool IsNullDescriptor { get; }

    public int LowerBound { get; }

    public byte[] Bytes { get; }

    public static ByteSafeArrayProjection NullDescriptor { get; } = new(true, 0, []);

    public static ByteSafeArrayProjection FromBytes(ReadOnlySpan<byte> bytes, int lowerBound = 0) =>
        new(false, lowerBound, bytes.ToArray());

    public OwnedVariant ToOwnedVariant()
    {
        if (IsNullDescriptor)
        {
            return OwnedVariant.TakeArray(0, VarType.UI1);
        }
        nint psa = SafeArrays.Create(VarType.UI1, (LowerBound, Bytes.Length));
        if (Bytes.Length > 0)
        {
            void* data = null;
            int hr = OleAut.SafeArrayAccessData(psa, &data);
            if (hr != OleAut.S_OK)
            {
                _ = OleAut.SafeArrayDestroy(psa);
                throw new AutomationServiceException("SafeArrayAccessData", hr);
            }
            try
            {
                Bytes.AsSpan().CopyTo(new Span<byte>(data, Bytes.Length));
            }
            finally
            {
                _ = OleAut.SafeArrayUnaccessData(psa);
            }
        }
        return OwnedVariant.TakeArray(psa, VarType.UI1);
    }

    public bool Equals(ByteSafeArrayProjection? other) =>
        other is not null
        && IsNullDescriptor == other.IsNullDescriptor
        && LowerBound == other.LowerBound
        && Bytes.AsSpan().SequenceEqual(other.Bytes);

    public override bool Equals(object? obj) => Equals(obj as ByteSafeArrayProjection);

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(IsNullDescriptor);
        hc.Add(LowerBound);
        hc.AddBytes(Bytes);
        return hc.ToHashCode();
    }
}

/// <summary>
/// Lossless managed projection of canonical Automation <see cref="NativeVariant"/> values (W-02/native-declarations-values;
/// II-13 §33 T-INT-25). Distinguishes <c>VT_EMPTY</c>, <c>VT_NULL</c>, <c>VT_ERROR</c>, exact <c>VT_CY</c> scaled
/// 64-bit integer, full 96-bit+scale+sign <c>VT_DECIMAL</c> (including negative zero), exact <c>VT_DATE</c> IEEE-754
/// bit pattern, null/empty/embedded-NUL <c>VT_BSTR</c>, and <c>VT_ARRAY | VT_UI1</c> (including empty and non-zero lower bounds).
/// </summary>
public sealed unsafe class ManagedVariantProjection : IEquatable<ManagedVariantProjection>
{
    private ManagedVariantProjection(VarType variantType, object? payload)
    {
        VariantType = variantType;
        Payload = payload;
    }

    public VarType VariantType { get; }

    public object? Payload { get; }

    public static ManagedVariantProjection Empty { get; } = new(VarType.Empty, null);

    public static ManagedVariantProjection Null { get; } = new(VarType.Null, null);

    public static ManagedVariantProjection FromError(AutomationErrorProjection value) => new(VarType.Error, value);

    public static ManagedVariantProjection FromBoolean(bool value) => new(VarType.Bool, value);

    public static ManagedVariantProjection FromByte(byte value) => new(VarType.UI1, value);

    public static ManagedVariantProjection FromInt16(short value) => new(VarType.I2, value);

    public static ManagedVariantProjection FromInt32(int value) => new(VarType.I4, value);

    public static ManagedVariantProjection FromInt64(long value) => new(VarType.I8, value);

    public static ManagedVariantProjection FromSingle(float value) => new(VarType.R4, BitConverter.SingleToInt32Bits(value));

    public static ManagedVariantProjection FromDouble(double value) => new(VarType.R8, BitConverter.DoubleToInt64Bits(value));

    public static ManagedVariantProjection FromCurrency(CurrencyProjection value) => new(VarType.Currency, value);

    public static ManagedVariantProjection FromDate(OleDateProjection value) => new(VarType.Date, value);

    public static ManagedVariantProjection FromDecimal(DecimalValue value) => new(VarType.Decimal, value);

    public static ManagedVariantProjection FromBstr(BstrProjection value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(VarType.Bstr, value);
    }

    public static ManagedVariantProjection FromByteArray(ByteSafeArrayProjection value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(VarType.Array | VarType.UI1, value);
    }

    public static ManagedVariantProjection FromVariant(OwnedVariant source, bool dereferenceByRef = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        return FromVariant(source.Pointer, dereferenceByRef);
    }

    public static ManagedVariantProjection FromVariant(NativeVariant* source, bool dereferenceByRef = false)
    {
        if (!TryFromVariant(source, out ManagedVariantProjection? projection, out string? refusal, dereferenceByRef))
        {
            throw new InvalidOperationException(refusal);
        }
        return projection!;
    }

    public static bool TryFromVariant(
        NativeVariant* source,
        out ManagedVariantProjection? projection,
        out string? refusal,
        bool dereferenceByRef = false)
    {
        projection = null;
        refusal = null;
        if (source is null)
        {
            refusal = "Null source VARIANT pointer.";
            return false;
        }

        NativeVariant cell;
        if (VarTypes.IsByRef(source->Type))
        {
            if (!dereferenceByRef)
            {
                refusal = $"ByRef VARIANT ({source->Type}) requires dereferenceByRef=true for by-value managed projection.";
                return false;
            }
            if (!ByRefVariants.TryDereference(source, out cell, out refusal))
            {
                return false;
            }
        }
        else
        {
            cell = *source;
        }

        VarType vt = cell.Type;
        if (vt == VarType.Empty)
        {
            projection = Empty;
            return true;
        }
        if (vt == VarType.Null)
        {
            projection = Null;
            return true;
        }
        if (vt == VarType.Error)
        {
            projection = FromError(new AutomationErrorProjection(*(int*)&cell.Int64));
            return true;
        }
        if (vt == VarType.Bool)
        {
            projection = FromBoolean(*(short*)&cell.Int64 != 0);
            return true;
        }
        if (vt == VarType.UI1)
        {
            projection = FromByte(*(byte*)&cell.Int64);
            return true;
        }
        if (vt == VarType.I2)
        {
            projection = FromInt16(*(short*)&cell.Int64);
            return true;
        }
        if (vt == VarType.I4)
        {
            projection = FromInt32(*(int*)&cell.Int64);
            return true;
        }
        if (vt == VarType.I8)
        {
            projection = FromInt64(cell.Int64);
            return true;
        }
        if (vt == VarType.R4)
        {
            projection = new ManagedVariantProjection(VarType.R4, *(int*)&cell.Int64);
            return true;
        }
        if (vt == VarType.R8)
        {
            projection = new ManagedVariantProjection(VarType.R8, cell.Int64);
            return true;
        }
        if (vt == VarType.Currency)
        {
            projection = FromCurrency(new CurrencyProjection(cell.Int64));
            return true;
        }
        if (vt == VarType.Date)
        {
            projection = FromDate(OleDateProjection.FromBits(cell.Int64));
            return true;
        }
        if (vt == VarType.Decimal)
        {
            if (!OwnedVariant.TryReadDecimal(cell, out DecimalValue dec, out refusal))
            {
                return false;
            }
            projection = FromDecimal(dec);
            return true;
        }
        if (vt == VarType.Bstr)
        {
            nint bstr = cell.Pointer;
            if (bstr == 0)
            {
                projection = FromBstr(BstrProjection.Null);
                return true;
            }
            uint byteLen = OleAut.SysStringByteLen(bstr);
            if (byteLen > int.MaxValue)
            {
                refusal = $"BSTR byte length {byteLen} exceeds Int32 range.";
                return false;
            }
            projection = FromBstr(BstrProjection.FromBytes(new ReadOnlySpan<byte>((void*)bstr, (int)byteLen)));
            return true;
        }
        if (vt == (VarType.Array | VarType.UI1))
        {
            nint psa = cell.Pointer;
            if (psa == 0)
            {
                projection = FromByteArray(ByteSafeArrayProjection.NullDescriptor);
                return true;
            }
            uint dims = OleAut.SafeArrayGetDim(psa);
            if (dims != 1)
            {
                refusal = $"ByteSafeArrayProjection requires 1D array, got {dims}D.";
                return false;
            }
            uint elemSize = OleAut.SafeArrayGetElemsize(psa);
            if (elemSize != 1)
            {
                refusal = $"ByteSafeArrayProjection requires 1-byte elements, got {elemSize} bytes.";
                return false;
            }
            int hrLower = OleAut.SafeArrayGetLBound(psa, 1, out int lower);
            if (hrLower != OleAut.S_OK)
            {
                refusal = $"SafeArrayGetLBound failed with {OleAut.Hr(hrLower)}.";
                return false;
            }
            int hrUpper = OleAut.SafeArrayGetUBound(psa, 1, out int upper);
            if (hrUpper != OleAut.S_OK)
            {
                refusal = $"SafeArrayGetUBound failed with {OleAut.Hr(hrUpper)}.";
                return false;
            }
            if (!SafeArrays.TryComputeDimensionCount(lower, upper, out int count))
            {
                refusal = $"SAFEARRAY dimension 1 bounds [{lower}, {upper}] are out of Int32 element-count range.";
                return false;
            }
            if (count == 0)
            {
                projection = FromByteArray(new ByteSafeArrayProjection(false, lower, []));
                return true;
            }
            void* data = null;
            int hr = OleAut.SafeArrayAccessData(psa, &data);
            if (hr != OleAut.S_OK)
            {
                refusal = $"SafeArrayAccessData failed with {OleAut.Hr(hr)}.";
                return false;
            }
            try
            {
                if (data is null)
                {
                    refusal = "SafeArrayAccessData returned a null data pointer.";
                    return false;
                }
                byte[] copy = new ReadOnlySpan<byte>(data, count).ToArray();
                projection = FromByteArray(new ByteSafeArrayProjection(false, lower, copy));
                return true;
            }
            finally
            {
                _ = OleAut.SafeArrayUnaccessData(psa);
            }
        }

        refusal = $"NotModelled.ManagedProjection: {vt} has no lossless managed projection.";
        return false;
    }

    public OwnedVariant ToOwnedVariant() => VariantType switch
    {
        VarType.Empty => OwnedVariant.Empty(),
        VarType.Null => OwnedVariant.Null(),
        VarType.Error => ((AutomationErrorProjection)Payload!).ToOwnedVariant(),
        VarType.Bool => OwnedVariant.FromBoolean((bool)Payload!),
        VarType.UI1 => OwnedVariant.FromByte((byte)Payload!),
        VarType.I2 => OwnedVariant.FromInt16((short)Payload!),
        VarType.I4 => OwnedVariant.FromInt32((int)Payload!),
        VarType.I8 => OwnedVariant.FromInt64((long)Payload!),
        VarType.R4 => OwnedVariant.FromSingle(BitConverter.Int32BitsToSingle((int)Payload!)),
        VarType.R8 => OwnedVariant.FromDouble(BitConverter.Int64BitsToDouble((long)Payload!)),
        VarType.Currency => ((CurrencyProjection)Payload!).ToOwnedVariant(),
        VarType.Date => ((OleDateProjection)Payload!).ToOwnedVariant(),
        VarType.Decimal => OwnedVariant.FromDecimal((DecimalValue)Payload!),
        VarType.Bstr => ((BstrProjection)Payload!).ToOwnedVariant(),
        VarType.Array | VarType.UI1 => ((ByteSafeArrayProjection)Payload!).ToOwnedVariant(),
        _ => throw new InvalidOperationException($"Unsupported projection type {VariantType}."),
    };

    public bool Equals(ManagedVariantProjection? other) =>
        other is not null && VariantType == other.VariantType && Equals(Payload, other.Payload);

    public override bool Equals(object? obj) => Equals(obj as ManagedVariantProjection);

    public override int GetHashCode() => HashCode.Combine(VariantType, Payload);
}
