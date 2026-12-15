using System.Globalization;
using System.Runtime.InteropServices;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Portable;

namespace CalcDb.Isam.Portable;

/// <summary>
/// Portable <see cref="NativeValue"/> &lt;-&gt; <see cref="OwnedVariant"/> and <see cref="SeekKey"/> codec
/// (<c>W-08/portable-caller</c>, <c>R-ORACLE-1 FMT1-FAMILIES</c>, <c>T-INT-59</c>, <c>T-PLAT-01/04</c>).
/// Keeps all raw <see cref="NativeVariant"/> cell reads inside <c>CalcDb.Isam</c> so higher layers stay safe and
/// <c>IsAotCompatible</c>-clean without duplicating <see cref="ColumnFacts"/> or format decoders.
/// </summary>
public static unsafe class PortableNativeValueCodec
{
    /// <summary>
    /// Projects one decoded <see cref="NativeValue"/> into a freshly owned <see cref="OwnedVariant"/> matching ACE's
    /// exact <c>VT_*</c> mapping (<c>R-ORACLE-1 FMT1-FAMILIES</c>): BSTRs and byte SAFEARRAYs are independently owned
    /// copies so advancing or closing a cursor can never mutate previously returned values (<c>T-INT-59</c>).
    /// </summary>
    public static PortableServiceResult<OwnedVariant> ProjectToOwnedVariant(in NativeValue value, string fieldName)
    {
        switch (value.Kind)
        {
            case NativeKind.Null:
                return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.Null());

            case NativeKind.Boolean:
                return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromBoolean(value.Boolean));

            case NativeKind.Byte:
                return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromByte((byte)value.Integer));

            case NativeKind.Integer:
                return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromInt16((short)value.Integer));

            case NativeKind.Long:
                return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromInt32((int)value.Integer));

            case NativeKind.BigInt:
                return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromInt64(value.Integer));

            case NativeKind.Currency:
                return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromCurrency(value.Integer));

            case NativeKind.Single:
                return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromSingle(BitConverter.UInt32BitsToSingle((uint)value.Bits)));

            case NativeKind.Double:
                return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromDouble(BitConverter.UInt64BitsToDouble(value.Bits)));

            case NativeKind.DateTime:
                return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromDate(BitConverter.UInt64BitsToDouble(value.Bits)));

            case NativeKind.Decimal:
                if (value.Decimal.Magnitude > (UInt128)decimal.MaxValue || value.Scale > TargetDeclarations.Wasm32Ilp32.Decimal.MaxScale)
                {
                    return PortableServiceResult.Fail<OwnedVariant>(
                        PortableDaoErrorBridge.MakeRefusal(
                            "NotModelled.DecimalPrecision38",
                            $"Field '{fieldName}' Decimal magnitude exceeds 96-bit VT_DECIMAL range (precision > 28).",
                            source: "DAO.Field"));
                }
                return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromDecimal(
                    new DecimalValue(value.Scale, value.Decimal.Negative, value.Decimal.High32, value.Decimal.Low64)));

            case NativeKind.Text:
                return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromText(value.Text ?? string.Empty));

            case NativeKind.Guid:
                if (value.Bytes is not { Length: 16 } guidBytes)
                {
                    return PortableServiceResult.Fail<OwnedVariant>(
                        PortableHResults.E_FAIL,
                        "PortableValue.MalformedGuid",
                        $"Field '{fieldName}' GUID payload length is {value.Bytes?.Length ?? 0}, expected 16.");
                }
                return PortableServiceResult.Ok<OwnedVariant>(
                    OwnedVariant.FromText("{guid " + new Guid(guidBytes).ToString("B").ToUpperInvariant() + "}"));

            case NativeKind.Binary:
            case NativeKind.LongBinary:
                if (value.Bytes is { Length: > 0 } raw)
                {
                    return PortableServiceResult.Ok<OwnedVariant>(ByteSafeArrayProjection.FromBytes(raw).ToOwnedVariant());
                }
                // R-ORACLE-1 FMT1-FAMILIES: empty Binary/OLE projects as VT_NULL in DAO.
                return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.Null());

            case NativeKind.ExtendedDateTime:
                if (value.Bytes is { Length: ExtendedDateTimeCodec.PayloadBytes } extBytes &&
                    ExtendedDateTimeCodec.TryDecode(extBytes, out ExtendedDateTimeValue dt2))
                {
                    return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromText(dt2.FormatDao()));
                }
                return PortableServiceResult.Fail<OwnedVariant>(
                    PortableHResults.E_NOTIMPL,
                    "NotModelled.ExtendedDateTimeValue",
                    $"Field '{fieldName}' Extended Date/Time payload could not be decoded.");

            case NativeKind.CalculatedError:
                return value.Integer switch
                {
                    6 => PortableServiceResult.Fail<OwnedVariant>(PortableDaoErrorBridge.MakeDaoFailure(6, "DAO.Field", "Overflow")),
                    11 => PortableServiceResult.Fail<OwnedVariant>(PortableDaoErrorBridge.MakeDaoFailure(11, "DAO.Field", "Division by zero")),
                    13 => PortableServiceResult.Fail<OwnedVariant>(PortableDaoErrorBridge.MakeDaoFailure(13, "DAO.Field", "Type mismatch")),
                    _ => PortableServiceResult.Fail<OwnedVariant>(
                        PortableHResults.E_NOTIMPL,
                        "NotModelled.CalculatedError",
                        $"Calculated column '{fieldName}' error code {value.Integer} is not modelled."),
                };

            default:
                return PortableServiceResult.Fail<OwnedVariant>(
                    PortableHResults.E_NOTIMPL,
                    "NotModelled.FieldValueKind",
                    $"Field '{fieldName}' value kind '{value.Kind}' is not modelled for portable projection.");
        }
    }

    private const byte AutoGuidFlag = 0x40;
    private const byte HyperlinkFlag = 0x80;
    private const int HyperlinkFieldAttribute = 0x8000;

    /// <summary>Computes DAO <c>Field.Attributes</c> for a read-only column (<c>R-FMT-1 FMT1-FAMILIES</c>, <c>TableDefs.cs:1926-1951</c>).</summary>
    public static int? ComputeReadOnlyFieldAttributes(ColumnDescriptor column)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (column.CalculatedResultType is not null)
        {
            return 2; // dbVariableField on TableDef calculated columns (r-q59-ready-gate/calc-field-expression-accdb).
        }
        if ((column.Flags & HyperlinkFlag) != 0)
        {
            return HyperlinkFieldAttribute | (column.IsFixed ? 1 : 2);
        }
        if ((column.Flags & AutoGuidFlag) != 0 && column.TypeCode != NativeTypes.Guid)
        {
            return null;
        }
        int attr = column.IsFixed ? 1 : 2; // dbFixedField (1) vs dbVariableField (2)
        if (column.IsAutoNumber)
        {
            attr |= 16; // dbAutoIncrField
        }
        return attr;
    }

    /// <summary>Computes DAO <c>Field.Size</c> including Decimal (16 for prec 1..28, 20 for prec 38) and Complex (4) (<c>TableDefs.cs:1977-2007</c>).</summary>
    public static int? ComputeFieldSize(ColumnDescriptor column)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (column.CalculatedResultType is null)
        {
            if (column.TypeCode == NativeTypes.Numeric)
            {
                return column.NumericPrecision is >= 1 and <= 28 ? 16 : column.NumericPrecision == 38 ? 20 : null;
            }
            if (column.TypeCode == NativeTypes.Complex)
            {
                return 4;
            }
        }
        return ColumnFacts.Size(column);
    }

    /// <summary>Computes DAO <c>Field.CollatingOrder</c> (<c>TableDefs.cs:1960-1962</c>: Decimal precision, else column sort word or 1024).</summary>
    public static int ComputeFieldCollatingOrder(ColumnDescriptor column)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (column.TypeCode == NativeTypes.Numeric && column.CalculatedResultType is null)
        {
            return column.NumericPrecision;
        }
        ushort word = (ushort)column.TypeInfo;
        return word == 0 ? 1024 : word;
    }

    /// <summary>Reads a 32-bit unsigned handle token from an <see cref="OwnedVariant"/> (<c>VT_I4</c>).</summary>
    public static bool TryReadHandleAddress(OwnedVariant variant, out uint address)
    {
        ArgumentNullException.ThrowIfNull(variant);
        if (variant.Type == VarType.I4)
        {
            address = unchecked((uint)variant.AsInt32());
            return true;
        }
        address = 0;
        return false;
    }

    /// <summary>Reads an exact UTF-16 string from a <c>VT_BSTR</c> variant (returns empty string for null BSTR).</summary>
    public static bool TryReadString(OwnedVariant variant, out string text)
    {
        ArgumentNullException.ThrowIfNull(variant);
        if (variant.Type != VarType.Bstr)
        {
            text = string.Empty;
            return false;
        }
        byte[]? bytes = variant.BstrBytes();
        if (bytes is null || bytes.Length == 0)
        {
            text = string.Empty;
            return true;
        }
        if ((bytes.Length & 1) != 0)
        {
            text = string.Empty;
            return false;
        }
        text = new string(MemoryMarshal.Cast<byte, char>(bytes));
        return true;
    }

    /// <summary>Reads an integer index or ordinal from a variant (<c>VT_I2</c>, <c>VT_I4</c>, <c>VT_UI1</c>, <c>VT_I8</c>).</summary>
    public static bool TryReadInt32(OwnedVariant variant, out int value)
    {
        ArgumentNullException.ThrowIfNull(variant);
        NativeVariant* cell = variant.Pointer;
        switch (variant.Type)
        {
            case VarType.UI1:
                value = *(byte*)&cell->Int64;
                return true;
            case VarType.I2:
                value = *(short*)&cell->Int64;
                return true;
            case VarType.I4:
                value = *(int*)&cell->Int64;
                return true;
            case VarType.I8 when cell->Int64 is >= int.MinValue and <= int.MaxValue:
                value = (int)cell->Int64;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    /// <summary>Reads a Boolean flag from a variant (<c>VT_BOOL</c>, or non-zero integer).</summary>
    public static bool TryReadBoolean(OwnedVariant variant, out bool value)
    {
        ArgumentNullException.ThrowIfNull(variant);
        NativeVariant* cell = variant.Pointer;
        switch (variant.Type)
        {
            case VarType.Bool:
                value = *(short*)&cell->Int64 != 0;
                return true;
            case VarType.I2:
                value = *(short*)&cell->Int64 != 0;
                return true;
            case VarType.I4:
                value = *(int*)&cell->Int64 != 0;
                return true;
            default:
                value = false;
                return false;
        }
    }

    /// <summary>Reads a single-precision float from a variant (<c>VT_R4</c>, <c>VT_R8</c>, or integer).</summary>
    public static bool TryReadSingle(OwnedVariant variant, out float value)
    {
        ArgumentNullException.ThrowIfNull(variant);
        NativeVariant* cell = variant.Pointer;
        switch (variant.Type)
        {
            case VarType.R4:
                value = *(float*)&cell->Int64;
                return true;
            case VarType.R8:
                value = (float)cell->Double;
                return true;
            case VarType.I2:
                value = *(short*)&cell->Int64;
                return true;
            case VarType.I4:
                value = *(int*)&cell->Int64;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    /// <summary>Reads a 1-D byte array (<c>VT_ARRAY | VT_UI1</c>) via <see cref="ManagedVariantProjection"/>.</summary>
    public static bool TryReadByteArray(OwnedVariant variant, out byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(variant);
        if (ManagedVariantProjection.TryFromVariant(variant.Pointer, out ManagedVariantProjection? proj, out _) &&
            proj is { VariantType: VarType.Array | VarType.UI1, Payload: ByteSafeArrayProjection { IsNullDescriptor: false } arr })
        {
            bytes = [.. arr.Bytes];
            return true;
        }
        bytes = [];
        return false;
    }

    /// <summary>Checks whether <paramref name="variant"/> is the COM omitted-argument sentinel <c>VT_ERROR(DISP_E_PARAMNOTFOUND)</c>.</summary>
    public static bool IsMissingParam(OwnedVariant variant)
    {
        ArgumentNullException.ThrowIfNull(variant);
        return variant.Type == VarType.Error &&
               *(int*)&variant.Pointer->Int64 == PortableHResults.DISP_E_PARAMNOTFOUND;
    }

    /// <summary>Checks whether <paramref name="variant"/> is <c>VT_EMPTY</c> or <c>VT_ERROR(DISP_E_PARAMNOTFOUND)</c>.</summary>
    public static bool IsMissingOrEmpty(OwnedVariant variant)
    {
        ArgumentNullException.ThrowIfNull(variant);
        return variant.Type == VarType.Empty || IsMissingParam(variant);
    }

    /// <summary>
    /// Converts one <see cref="OwnedVariant"/> Seek argument into a typed <see cref="SeekKey"/> for
    /// <paramref name="column"/> (<c>R-CURSOR-1 CUR-SEEK</c>, <c>r-cursor-1/seek-arguments</c>).
    /// </summary>
    public static PortableServiceResult<SeekKey> TryConvertSeekKey(
        OwnedVariant arg,
        ColumnDescriptor column,
        uint lcid = 0x0409)
    {
        ArgumentNullException.ThrowIfNull(arg);
        ArgumentNullException.ThrowIfNull(column);

        if (arg.Type is VarType.Null or VarType.Empty)
        {
            if (column.TypeCode == NativeTypes.Boolean)
            {
                return PortableServiceResult.Fail<SeekKey>(
                    PortableDaoErrorBridge.MakeDaoFailure(3162, "DAO.Recordset", PortableDaoErrorBridge.NullToNonVariant));
            }
            return PortableServiceResult.Ok<SeekKey>(new SeekKey(KeyValue.Null));
        }

        switch (column.TypeCode)
        {
            case NativeTypes.Boolean:
            {
                if (TryReadBoolean(arg, out bool b))
                {
                    return PortableServiceResult.Ok<SeekKey>(new SeekKey(new KeyValue(KeyValueKind.Boolean, Boolean: b)));
                }
                using OwnedVariant? coerced = OwnedVariant.ChangeType(arg.Pointer, VarType.Bool, lcid, out _);
                if (coerced is not null && TryReadBoolean(coerced, out bool cb))
                {
                    return PortableServiceResult.Ok<SeekKey>(new SeekKey(new KeyValue(KeyValueKind.Boolean, Boolean: cb)));
                }
                return ConversionError();
            }

            case NativeTypes.Byte:
            case NativeTypes.Integer:
            case NativeTypes.Long:
                return ConvertIntegerSeekKey(arg, column.TypeCode, lcid);

            case NativeTypes.Currency:
            {
                using OwnedVariant? coerced = arg.Type == VarType.Currency
                    ? null
                    : OwnedVariant.ChangeType(arg.Pointer, VarType.Currency, lcid, out _);
                OwnedVariant src = coerced ?? arg;
                if (src.Type != VarType.Currency)
                {
                    return ConversionError();
                }
                return PortableServiceResult.Ok<SeekKey>(new SeekKey(new KeyValue(KeyValueKind.ScaledCurrency, Integer: src.Pointer->Int64)));
            }

            case NativeTypes.Single:
            {
                using OwnedVariant? coerced = arg.Type == VarType.R4
                    ? null
                    : OwnedVariant.ChangeType(arg.Pointer, VarType.R4, lcid, out _);
                OwnedVariant src = coerced ?? arg;
                if (src.Type != VarType.R4)
                {
                    return ConversionError();
                }
                uint bits = *(uint*)&src.Pointer->Int64;
                return PortableServiceResult.Ok<SeekKey>(new SeekKey(new KeyValue(KeyValueKind.FloatBits, Bits: bits)));
            }

            case NativeTypes.Double:
            case NativeTypes.DateTime:
            {
                VarType targetVt = column.TypeCode == NativeTypes.DateTime ? VarType.Date : VarType.R8;
                using OwnedVariant? coerced = arg.Type == targetVt
                    ? null
                    : OwnedVariant.ChangeType(arg.Pointer, targetVt, lcid, out _);
                OwnedVariant src = coerced ?? arg;
                if (src.Type != targetVt)
                {
                    return ConversionError();
                }
                ulong bits = (ulong)src.Pointer->Int64;
                return PortableServiceResult.Ok<SeekKey>(new SeekKey(new KeyValue(KeyValueKind.FloatBits, Bits: bits)));
            }

            case NativeTypes.Text:
            case NativeTypes.Memo:
            {
                if (TryReadString(arg, out string direct))
                {
                    return PortableServiceResult.Ok<SeekKey>(new SeekKey(KeyValue.OfText(direct.AsMemory())));
                }
                using OwnedVariant? coerced = OwnedVariant.ChangeType(arg.Pointer, VarType.Bstr, lcid, out _);
                if (coerced is not null && TryReadString(coerced, out string converted))
                {
                    return PortableServiceResult.Ok<SeekKey>(new SeekKey(KeyValue.OfText(converted.AsMemory())));
                }
                return ConversionError();
            }

            case NativeTypes.Numeric:
                // ACE coerces non-null Numeric Seek keys through Null key handling (Recordset.cs:988-993).
                return PortableServiceResult.Ok<SeekKey>(new SeekKey(KeyValue.Null));

            case NativeTypes.Binary:
                if (TryReadByteArray(arg, out byte[] raw))
                {
                    return raw.Length == 0
                        ? PortableServiceResult.Ok<SeekKey>(new SeekKey(KeyValue.Null))
                        : PortableServiceResult.Ok<SeekKey>(new SeekKey(KeyValue.OfBytes(raw)));
                }
                if (TryReadString(arg, out string binStr))
                {
                    byte[] rawStr = arg.BstrBytes() ?? [];
                    return rawStr.Length == 0
                        ? PortableServiceResult.Ok<SeekKey>(new SeekKey(KeyValue.Null))
                        : PortableServiceResult.Ok<SeekKey>(new SeekKey(KeyValue.OfBytes(rawStr)));
                }
                return ConversionError();

            case NativeTypes.Guid:
                if (TryReadString(arg, out string gs))
                {
                    string trimmed = gs.Trim();
                    if (trimmed.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase) && trimmed.EndsWith('}'))
                    {
                        string inner = trimmed[6..^1].Trim();
                        if (inner.StartsWith('{') && inner.EndsWith('}') && Guid.TryParse(inner, out Guid parsed))
                        {
                            return PortableServiceResult.Ok<SeekKey>(new SeekKey(KeyValue.OfBytes(parsed.ToByteArray())));
                        }
                    }
                }
                return ConversionError();

            case NativeTypes.BigInt:
            case NativeTypes.ExtendedDateTime:
                return ConversionError();

            default:
                return PortableServiceResult.Fail<SeekKey>(
                    PortableHResults.E_NOTIMPL,
                    "NotModelled.SeekKeyType",
                    $"Seek key conversion for column '{column.Name}' (native type {column.TypeCode}) is not modelled.");
        }
    }

    /// <summary>Parses a DAO Seek comparison string (<c>=</c>, <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c>, <c>&gt;=</c>).</summary>
    public static bool TryParseSeekOperator(string comparison, out SeekOperator op)
    {
        switch (comparison)
        {
            case "=":
                op = SeekOperator.Equal;
                return true;
            case "<":
                op = SeekOperator.Less;
                return true;
            case "<=":
                op = SeekOperator.LessOrEqual;
                return true;
            case ">":
                op = SeekOperator.Greater;
                return true;
            case ">=":
                op = SeekOperator.GreaterOrEqual;
                return true;
            default:
                op = default;
                return false;
        }
    }

    private static PortableServiceResult<SeekKey> ConvertIntegerSeekKey(OwnedVariant arg, byte typeCode, uint lcid)
    {
        (long min, long max) = typeCode switch
        {
            NativeTypes.Byte => (0L, 255L),
            NativeTypes.Integer => ((long)short.MinValue, (long)short.MaxValue),
            _ => ((long)int.MinValue, (long)int.MaxValue),
        };

        if (TryReadInt32(arg, out int i32))
        {
            if (i32 < min || i32 > max)
            {
                return ConversionError();
            }
            return PortableServiceResult.Ok<SeekKey>(new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: i32)));
        }

        // Preserve fractional Seek key discrimination (r-cursor-1/seek-arguments: '=' 1.5 on Long is NoMatch).
        using OwnedVariant? dblVar = arg.Type == VarType.R8
            ? null
            : OwnedVariant.ChangeType(arg.Pointer, VarType.R8, lcid, out _);
        OwnedVariant src = dblVar ?? arg;
        if (src.Type != VarType.R8)
        {
            return ConversionError();
        }

        double d = src.AsDouble();
        if (double.IsNaN(d) || double.IsInfinity(d) || d < min || d > max)
        {
            return ConversionError();
        }

        double floor = Math.Floor(d);
        long whole = (long)floor;
        bool inexactAbove = d > floor;
        return PortableServiceResult.Ok<SeekKey>(new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: whole), InexactAbove: inexactAbove));
    }

    private static PortableServiceResult<SeekKey> ConversionError() =>
        PortableServiceResult.Fail<SeekKey>(
            PortableDaoErrorBridge.MakeDaoFailure(3421, "DAO.Recordset", PortableDaoErrorBridge.ConversionError));
}
