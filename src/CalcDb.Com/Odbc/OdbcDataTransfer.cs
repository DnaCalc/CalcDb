using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CalcDb.Foundation;
using CalcDb.Values;
using static CalcDb.Com.Odbc.OdbcAbiConstants;

namespace CalcDb.Com.Odbc;

/// <summary>Outcome of writing one ODBC result value or reading one ODBC parameter value.</summary>
internal readonly record struct OdbcTransferOutcome(
    short ReturnCode,
    string SqlState,
    string Message)
{
    public static OdbcTransferOutcome Success { get; } = new(SQL_SUCCESS, "00000", string.Empty);

    public static OdbcTransferOutcome Warning(string sqlState, string message) =>
        new(SQL_SUCCESS_WITH_INFO, sqlState, message);

    public static OdbcTransferOutcome Error(string sqlState, string message) =>
        new(SQL_ERROR, sqlState, message);
}

/// <summary>
/// Exact Windows x64 ODBC 3.8 value conversion and buffer transfer engine (II-14 §§32–34; F-178, F-179;
/// <c>T-PLAT-59..62</c>; <c>W-L6/bound-query-streams</c> <c>nn75</c>).
/// Uses shared <c>CalcDb.Values</c> (<see cref="NativeVariant"/>, <see cref="OwnedVariant"/>, <see cref="DecimalValue"/>,
/// <see cref="Bstrs"/>, <see cref="SafeArrays"/>) with zero direct <c>oleaut32.dll</c> P/Invokes and zero reflection.
/// </summary>
internal static unsafe class OdbcDataTransfer
{
    // Windows-1252 high-byte (0x80..0x9F) Unicode code points (0xA0..0xFF are identical to Latin-1 U+00A0..U+00FF).
    private static readonly char[] Cp1252High80To9F =
    [
        '\u20AC', '\u0081', '\u201A', '\u0192', '\u201E', '\u2026', '\u2020', '\u2021',
        '\u02C6', '\u2030', '\u0160', '\u2039', '\u0152', '\u008D', '\u017D', '\u008F',
        '\u0090', '\u2018', '\u2019', '\u201C', '\u201D', '\u2022', '\u2013', '\u2014',
        '\u02DC', '\u2122', '\u0161', '\u203A', '\u0153', '\u009D', '\u017E', '\u0178',
    ];

    public static byte[] EncodeCp1252(ReadOnlySpan<char> chars)
    {
        if (chars.IsEmpty)
        {
            return [];
        }
        byte[] result = new byte[chars.Length];
        for (int i = 0; i < chars.Length; i++)
        {
            char ch = chars[i];
            if (ch <= 0x7F || (ch >= 0xA0 && ch <= 0xFF))
            {
                result[i] = (byte)ch;
            }
            else
            {
                result[i] = MapUnicodeToCp1252High(ch);
            }
        }
        return result;
    }

    public static string DecodeCp1252(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return string.Empty;
        }
        return string.Create(bytes.Length, bytes, static (dest, src) =>
        {
            for (int i = 0; i < src.Length; i++)
            {
                byte b = src[i];
                dest[i] = b is >= 0x80 and <= 0x9F ? Cp1252High80To9F[b - 0x80] : (char)b;
            }
        });
    }

    private static byte MapUnicodeToCp1252High(char ch)
    {
        for (int i = 0; i < Cp1252High80To9F.Length; i++)
        {
            if (Cp1252High80To9F[i] == ch)
            {
                return (byte)(0x80 + i);
            }
        }
        return (byte)'?';
    }

    /// <summary>
    /// Writes a <see cref="NativeVariant"/> cell value into an ODBC x64 application buffer using exact widths,
    /// checked bounds, 8-byte <c>SQLLEN</c> indicators, and zero guard-byte overrun (II-14 §32 F-178/F-179).
    /// </summary>
    public static OdbcTransferOutcome WriteVariantToBuffer(
        in NativeVariant value,
        OdbcColumnMetadata column,
        short requestedCType,
        nint targetDataPtr,
        nint bufferLength,
        nint targetLenPtr,
        nint targetIndPtr,
        bool hasExplicitNumericPrecisionScale,
        short explicitPrecision,
        short explicitScale)
    {
        VarType vt = (VarType)value.Vt;
        if (vt is VarType.Null or VarType.Empty)
        {
            if (targetIndPtr == 0)
            {
                return OdbcTransferOutcome.Error("22002", "Indicator variable required but not supplied.");
            }
            *(nint*)targetIndPtr = SQL_NULL_DATA;
            return OdbcTransferOutcome.Success;
        }

        short cType = requestedCType == SQL_C_DEFAULT
            ? OdbcTypeMapping.ResolveDefaultCType(column.ConciseType)
            : requestedCType;

        switch (cType)
        {
            case SQL_C_SLONG:
            case SQL_C_LONG:
                return TryExtractInt64(value, out long i4Src, out bool i4Frac, out bool i4Overflow)
                    ? i4Src is < int.MinValue or > int.MaxValue || i4Overflow
                        ? OdbcTransferOutcome.Error("22003", "Numeric value out of range for SQL_C_SLONG.")
                        : WriteFixed((int)i4Src, targetDataPtr, targetLenPtr, targetIndPtr, i4Frac)
                    : OdbcTransferOutcome.Error("22018", "Invalid character value for cast specification to SQL_C_SLONG.");

            case SQL_C_ULONG:
                return TryExtractUInt64(value, out ulong u4Src, out bool u4Frac, out bool u4Overflow)
                    ? u4Src > uint.MaxValue || u4Overflow
                        ? OdbcTransferOutcome.Error("22003", "Numeric value out of range for SQL_C_ULONG.")
                        : WriteFixed((uint)u4Src, targetDataPtr, targetLenPtr, targetIndPtr, u4Frac)
                    : OdbcTransferOutcome.Error("22018", "Invalid character value for cast specification to SQL_C_ULONG.");

            case SQL_C_SSHORT:
            case SQL_C_SHORT:
                return TryExtractInt64(value, out long i2Src, out bool i2Frac, out bool i2Overflow)
                    ? i2Src is < short.MinValue or > short.MaxValue || i2Overflow
                        ? OdbcTransferOutcome.Error("22003", "Numeric value out of range for SQL_C_SSHORT.")
                        : WriteFixed((short)i2Src, targetDataPtr, targetLenPtr, targetIndPtr, i2Frac)
                    : OdbcTransferOutcome.Error("22018", "Invalid character value for cast specification to SQL_C_SSHORT.");

            case SQL_C_USHORT:
                return TryExtractUInt64(value, out ulong u2Src, out bool u2Frac, out bool u2Overflow)
                    ? u2Src > ushort.MaxValue || u2Overflow
                        ? OdbcTransferOutcome.Error("22003", "Numeric value out of range for SQL_C_USHORT.")
                        : WriteFixed((ushort)u2Src, targetDataPtr, targetLenPtr, targetIndPtr, u2Frac)
                    : OdbcTransferOutcome.Error("22018", "Invalid character value for cast specification to SQL_C_USHORT.");

            case SQL_C_TINYINT:
            case SQL_C_STINYINT:
                return TryExtractInt64(value, out long i1Src, out bool i1Frac, out bool i1Overflow)
                    ? i1Src is < sbyte.MinValue or > sbyte.MaxValue || i1Overflow
                        ? OdbcTransferOutcome.Error("22003", "Numeric value out of range for SQL_C_STINYINT.")
                        : WriteFixed((sbyte)i1Src, targetDataPtr, targetLenPtr, targetIndPtr, i1Frac)
                    : OdbcTransferOutcome.Error("22018", "Invalid character value for cast specification to SQL_C_STINYINT.");

            case SQL_C_UTINYINT:
                return TryExtractUInt64(value, out ulong u1Src, out bool u1Frac, out bool u1Overflow)
                    ? u1Src > byte.MaxValue || u1Overflow
                        ? OdbcTransferOutcome.Error("22003", "Numeric value out of range for SQL_C_UTINYINT.")
                        : WriteFixed((byte)u1Src, targetDataPtr, targetLenPtr, targetIndPtr, u1Frac)
                    : OdbcTransferOutcome.Error("22018", "Invalid character value for cast specification to SQL_C_UTINYINT.");

            case SQL_C_BIT:
                return TryExtractBit(value, out byte bitVal)
                    ? WriteFixed(bitVal, targetDataPtr, targetLenPtr, targetIndPtr, fractionalTruncated: false)
                    : OdbcTransferOutcome.Error("22018", "Invalid value for cast specification to SQL_C_BIT.");

            case SQL_C_SBIGINT:
                return TryExtractInt64(value, out long i8Src, out bool i8Frac, out bool i8Overflow)
                    ? i8Overflow
                        ? OdbcTransferOutcome.Error("22003", "Numeric value out of range for SQL_C_SBIGINT.")
                        : WriteFixed(i8Src, targetDataPtr, targetLenPtr, targetIndPtr, i8Frac)
                    : OdbcTransferOutcome.Error("22018", "Invalid character value for cast specification to SQL_C_SBIGINT.");

            case SQL_C_UBIGINT:
                return TryExtractUInt64(value, out ulong u8Src, out bool u8Frac, out bool u8Overflow)
                    ? u8Overflow
                        ? OdbcTransferOutcome.Error("22003", "Numeric value out of range for SQL_C_UBIGINT.")
                        : WriteFixed(u8Src, targetDataPtr, targetLenPtr, targetIndPtr, u8Frac)
                    : OdbcTransferOutcome.Error("22018", "Invalid character value for cast specification to SQL_C_UBIGINT.");

            case SQL_C_FLOAT:
                if (!TryExtractDouble(value, out double r4Src))
                {
                    return OdbcTransferOutcome.Error("22018", "Invalid value for cast specification to SQL_C_FLOAT.");
                }
                if (double.IsNaN(r4Src) || double.IsInfinity(r4Src) || r4Src < float.MinValue || r4Src > float.MaxValue)
                {
                    return OdbcTransferOutcome.Error("22003", "Numeric value out of range for SQL_C_FLOAT.");
                }
                return WriteFixed((float)r4Src, targetDataPtr, targetLenPtr, targetIndPtr, fractionalTruncated: false);

            case SQL_C_DOUBLE:
                if (!TryExtractDouble(value, out double r8Src))
                {
                    return OdbcTransferOutcome.Error("22018", "Invalid value for cast specification to SQL_C_DOUBLE.");
                }
                if (!double.IsFinite(r8Src))
                {
                    return OdbcTransferOutcome.Error("22003", "Numeric value out of range for SQL_C_DOUBLE.");
                }
                return WriteFixed(r8Src, targetDataPtr, targetLenPtr, targetIndPtr, fractionalTruncated: false);

            case SQL_C_NUMERIC:
                if (!TryExtractDecimal(value, out decimal decVal, out bool decOverflow))
                {
                    return OdbcTransferOutcome.Error(
                        decOverflow ? "22003" : "22018",
                        decOverflow ? "Numeric value out of range for SQL_C_NUMERIC." : "Invalid value for cast specification to SQL_C_NUMERIC.");
                }
                SqlNumericStruct numStruct;
                bool numFrac = false;
                if (hasExplicitNumericPrecisionScale)
                {
                    if (explicitPrecision is < 1 or > 38 || explicitScale is < 0 or > 28 ||
                        !SqlNumericStruct.TryFromDecimalScaled(
                            decVal,
                            (byte)explicitPrecision,
                            (sbyte)explicitScale,
                            out numStruct,
                            out numFrac))
                    {
                        return OdbcTransferOutcome.Error("22003", "Numeric value out of range for configured ARD precision/scale.");
                    }
                }
                else
                {
                    numStruct = SqlNumericStruct.FromDecimal(decVal);
                }
                return WriteFixed(numStruct, targetDataPtr, targetLenPtr, targetIndPtr, numFrac);

            case SQL_C_TYPE_DATE:
                if (!TryExtractDateTime(value, out DateTime dtDate))
                {
                    return OdbcTransferOutcome.Error("22018", "Invalid value for cast specification to SQL_C_TYPE_DATE.");
                }
                SqlDateStruct dateStruct = new()
                {
                    Year = (short)dtDate.Year,
                    Month = (ushort)dtDate.Month,
                    Day = (ushort)dtDate.Day,
                };
                bool dateTrunc = dtDate.Hour != 0 || dtDate.Minute != 0 || dtDate.Second != 0 || dtDate.Millisecond != 0;
                return WriteFixed(dateStruct, targetDataPtr, targetLenPtr, targetIndPtr, dateTrunc);

            case SQL_C_TYPE_TIME:
                if (!TryExtractDateTime(value, out DateTime dtTime))
                {
                    return OdbcTransferOutcome.Error("22018", "Invalid value for cast specification to SQL_C_TYPE_TIME.");
                }
                SqlTimeStruct timeStruct = new()
                {
                    Hour = (ushort)dtTime.Hour,
                    Minute = (ushort)dtTime.Minute,
                    Second = (ushort)dtTime.Second,
                };
                bool timeTrunc = dtTime.Millisecond != 0;
                return WriteFixed(timeStruct, targetDataPtr, targetLenPtr, targetIndPtr, timeTrunc);

            case SQL_C_TYPE_TIMESTAMP:
                if (!TryExtractDateTime(value, out DateTime dtTs))
                {
                    return OdbcTransferOutcome.Error("22018", "Invalid value for cast specification to SQL_C_TYPE_TIMESTAMP.");
                }
                long subSecondTicks = dtTs.Ticks % TimeSpan.TicksPerSecond;
                SqlTimestampStruct tsStruct = new()
                {
                    Year = (short)dtTs.Year,
                    Month = (ushort)dtTs.Month,
                    Day = (ushort)dtTs.Day,
                    Hour = (ushort)dtTs.Hour,
                    Minute = (ushort)dtTs.Minute,
                    Second = (ushort)dtTs.Second,
                    Fraction = (uint)(subSecondTicks * 100), // nanoseconds
                };
                return WriteFixed(tsStruct, targetDataPtr, targetLenPtr, targetIndPtr, fractionalTruncated: false);

            case SQL_C_GUID:
                if (!TryExtractGuid(value, out Guid guidVal))
                {
                    return OdbcTransferOutcome.Error("22018", "Invalid value for cast specification to SQL_C_GUID.");
                }
                return WriteFixed(guidVal, targetDataPtr, targetLenPtr, targetIndPtr, fractionalTruncated: false);

            case SQL_C_WCHAR:
                if (!TryExtractWideBytes(value, column, out byte[] wideBytes))
                {
                    return OdbcTransferOutcome.Error("07006", "Restricted data type attribute violation converting to SQL_C_WCHAR.");
                }
                return WriteWideBytesBounded(wideBytes, targetDataPtr, bufferLength, targetLenPtr, targetIndPtr);

            case SQL_C_CHAR:
                if (!TryExtractAnsiBytes(value, column, out byte[] ansiBytes))
                {
                    return OdbcTransferOutcome.Error("07006", "Restricted data type attribute violation converting to SQL_C_CHAR.");
                }
                return WriteAnsiBytesBounded(ansiBytes, targetDataPtr, bufferLength, targetLenPtr, targetIndPtr);

            case SQL_C_BINARY:
                if (!TryExtractBinaryBytes(value, out byte[] rawBytes))
                {
                    return OdbcTransferOutcome.Error("07006", "Restricted data type attribute violation converting to SQL_C_BINARY.");
                }
                return WriteBinaryBytesBounded(rawBytes, targetDataPtr, bufferLength, targetLenPtr, targetIndPtr);

            default:
                return OdbcTransferOutcome.Error("07006", $"Unsupported target C data type {cType}.");
        }
    }

    /// <summary>
    /// Converts a <see cref="NativeVariant"/> into an owned byte payload for streaming <c>SQLGetData</c>
    /// (decoupled from LV page pins per II-14 §33).
    /// </summary>
    public static bool TryMaterializeForGetData(
        in NativeVariant value,
        OdbcColumnMetadata column,
        short resolvedCType,
        out byte[] payload,
        out string errorSqlState,
        out string errorMessage)
    {
        errorSqlState = "00000";
        errorMessage = string.Empty;

        switch (resolvedCType)
        {
            case SQL_C_BINARY:
                if (TryExtractBinaryBytes(value, out payload))
                {
                    return true;
                }
                errorSqlState = "07006";
                errorMessage = "Restricted data type attribute violation converting to SQL_C_BINARY.";
                return false;

            case SQL_C_WCHAR:
                if (TryExtractWideBytes(value, column, out payload))
                {
                    return true;
                }
                errorSqlState = "07006";
                errorMessage = "Restricted data type attribute violation converting to SQL_C_WCHAR.";
                return false;

            case SQL_C_CHAR:
                if (TryExtractAnsiBytes(value, column, out payload))
                {
                    return true;
                }
                errorSqlState = "07006";
                errorMessage = "Restricted data type attribute violation converting to SQL_C_CHAR.";
                return false;

            default:
                payload = [];
                errorSqlState = "07006";
                errorMessage = $"Type {resolvedCType} is not a variable-length streaming target.";
                return false;
        }
    }

    /// <summary>
    /// Reads one parameter value from an application buffer (or staged <c>SQLPutData</c> bytes) and produces an
    /// <see cref="OwnedVariant"/> ready for <c>CalcDb.Sql</c>'s <c>SelectCursor.Open</c>.
    /// </summary>
    public static bool TryReadParameterVariant(
        short valueType,
        short sqlParamType,
        nint dataPtr,
        nint bufferLength,
        nint strLenOrInd,
        bool hasIndPtr,
        out OwnedVariant? owned,
        out string sqlState,
        out string message)
    {
        owned = null;
        sqlState = "00000";
        message = string.Empty;

        if (hasIndPtr && strLenOrInd == SQL_NULL_DATA)
        {
            owned = OwnedVariant.Null();
            return true;
        }

        if (hasIndPtr && strLenOrInd == SQL_DEFAULT_PARAM)
        {
            sqlState = "07S01";
            message = "Invalid use of default parameter: Access SQL SELECT parameters have no default values.";
            return false;
        }

        short cType = valueType == SQL_C_DEFAULT
            ? OdbcTypeMapping.ResolveDefaultCType(sqlParamType)
            : valueType;

        if (dataPtr == 0)
        {
            // Zero-length variable buffer is valid if strLenOrInd == 0; otherwise null pointer error.
            if (OdbcTypeMapping.IsVariableLengthCType(cType) && hasIndPtr && strLenOrInd == 0)
            {
                return TryConvertBytesToOwnedVariant(cType, sqlParamType, ReadOnlySpan<byte>.Empty, out owned, out sqlState, out message);
            }
            sqlState = "HY009";
            message = "Invalid use of null parameter value pointer.";
            return false;
        }

        if (OdbcTypeMapping.IsVariableLengthCType(cType))
        {
            int byteCount;
            if (!hasIndPtr)
            {
                if (cType == SQL_C_WCHAR)
                {
                    byteCount = checked(MemoryMarshal.CreateReadOnlySpanFromNullTerminated((char*)dataPtr).Length * sizeof(ushort));
                }
                else if (cType == SQL_C_CHAR)
                {
                    byteCount = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)dataPtr).Length;
                }
                else
                {
                    if (bufferLength < 0 || bufferLength > int.MaxValue)
                    {
                        sqlState = "HY090";
                        message = $"Invalid binary parameter buffer length {bufferLength}.";
                        return false;
                    }
                    byteCount = (int)bufferLength;
                }
            }
            else if (strLenOrInd == SQL_NTS)
            {
                if (cType == SQL_C_WCHAR)
                {
                    byteCount = checked(MemoryMarshal.CreateReadOnlySpanFromNullTerminated((char*)dataPtr).Length * sizeof(ushort));
                }
                else if (cType == SQL_C_CHAR)
                {
                    byteCount = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)dataPtr).Length;
                }
                else
                {
                    sqlState = "HY090";
                    message = "SQL_NTS is not valid for SQL_C_BINARY parameter data.";
                    return false;
                }
            }
            else if (strLenOrInd < 0 || strLenOrInd > int.MaxValue)
            {
                sqlState = "HY090";
                message = $"Invalid parameter string or buffer length {strLenOrInd}.";
                return false;
            }
            else
            {
                byteCount = (int)strLenOrInd;
            }

            ReadOnlySpan<byte> raw = new((void*)dataPtr, byteCount);
            return TryConvertBytesToOwnedVariant(cType, sqlParamType, raw, out owned, out sqlState, out message);
        }

        int fixedSize = OdbcTypeMapping.GetFixedCTypeByteSize(cType);
        if (fixedSize <= 0)
        {
            sqlState = "07006";
            message = $"Unsupported parameter C data type {cType}.";
            return false;
        }

        ReadOnlySpan<byte> fixedBytes = new((void*)dataPtr, fixedSize);
        return TryConvertBytesToOwnedVariant(cType, sqlParamType, fixedBytes, out owned, out sqlState, out message);
    }

    /// <summary>
    /// Converts staged raw parameter bytes (from either bound parameter buffers or <c>SQLPutData</c> chunks) into an
    /// <see cref="OwnedVariant"/> matching the requested C type and SQL parameter type.
    /// </summary>
    public static bool TryConvertBytesToOwnedVariant(
        short valueType,
        short sqlParamType,
        ReadOnlySpan<byte> bytes,
        out OwnedVariant? owned,
        out string sqlState,
        out string message)
    {
        owned = null;
        sqlState = "00000";
        message = string.Empty;

        short cType = valueType == SQL_C_DEFAULT
            ? OdbcTypeMapping.ResolveDefaultCType(sqlParamType)
            : valueType;

        try
        {
            switch (cType)
            {
                case SQL_C_SLONG:
                case SQL_C_LONG:
                    if (bytes.Length < sizeof(int)) return FailLength(out sqlState, out message);
                    owned = OwnedVariant.FromInt32(MemoryMarshal.Read<int>(bytes));
                    return true;

                case SQL_C_ULONG:
                    if (bytes.Length < sizeof(uint)) return FailLength(out sqlState, out message);
                    uint u4 = MemoryMarshal.Read<uint>(bytes);
                    owned = u4 <= int.MaxValue ? OwnedVariant.FromInt32((int)u4) : OwnedVariant.FromInt64(u4);
                    return true;

                case SQL_C_SSHORT:
                case SQL_C_SHORT:
                    if (bytes.Length < sizeof(short)) return FailLength(out sqlState, out message);
                    owned = OwnedVariant.FromInt16(MemoryMarshal.Read<short>(bytes));
                    return true;

                case SQL_C_USHORT:
                    if (bytes.Length < sizeof(ushort)) return FailLength(out sqlState, out message);
                    owned = OwnedVariant.FromInt32(MemoryMarshal.Read<ushort>(bytes));
                    return true;

                case SQL_C_TINYINT:
                case SQL_C_STINYINT:
                    if (bytes.Length < 1) return FailLength(out sqlState, out message);
                    owned = OwnedVariant.FromInt16((sbyte)bytes[0]);
                    return true;

                case SQL_C_UTINYINT:
                    if (bytes.Length < 1) return FailLength(out sqlState, out message);
                    owned = OwnedVariant.FromByte(bytes[0]);
                    return true;

                case SQL_C_BIT:
                    if (bytes.Length < 1) return FailLength(out sqlState, out message);
                    owned = OwnedVariant.FromBoolean(bytes[0] != 0);
                    return true;

                case SQL_C_SBIGINT:
                    if (bytes.Length < sizeof(long)) return FailLength(out sqlState, out message);
                    owned = OwnedVariant.FromInt64(MemoryMarshal.Read<long>(bytes));
                    return true;

                case SQL_C_UBIGINT:
                    if (bytes.Length < sizeof(ulong)) return FailLength(out sqlState, out message);
                    ulong u8 = MemoryMarshal.Read<ulong>(bytes);
                    if (u8 > long.MaxValue)
                    {
                        sqlState = "22003";
                        message = "Unsigned 64-bit value exceeds signed 64-bit range.";
                        return false;
                    }
                    owned = OwnedVariant.FromInt64((long)u8);
                    return true;

                case SQL_C_FLOAT:
                    if (bytes.Length < sizeof(float)) return FailLength(out sqlState, out message);
                    owned = OwnedVariant.FromSingle(MemoryMarshal.Read<float>(bytes));
                    return true;

                case SQL_C_DOUBLE:
                    if (bytes.Length < sizeof(double)) return FailLength(out sqlState, out message);
                    owned = OwnedVariant.FromDouble(MemoryMarshal.Read<double>(bytes));
                    return true;

                case SQL_C_NUMERIC:
                    if (bytes.Length < sizeof(SqlNumericStruct)) return FailLength(out sqlState, out message);
                    SqlNumericStruct num = MemoryMarshal.Read<SqlNumericStruct>(bytes);
                    if (!num.TryToDecimal(out decimal dec))
                    {
                        sqlState = "22003";
                        message = "SQL_NUMERIC_STRUCT value is out of range.";
                        return false;
                    }
                    owned = OwnedVariant.FromDecimal(DecimalValue.FromDecimal(dec));
                    return true;

                case SQL_C_TYPE_DATE:
                    if (bytes.Length < sizeof(SqlDateStruct)) return FailLength(out sqlState, out message);
                    SqlDateStruct ds = MemoryMarshal.Read<SqlDateStruct>(bytes);
                    DateTime dateVal = new(ds.Year, ds.Month, ds.Day);
                    owned = OwnedVariant.FromDate(dateVal.ToOADate());
                    return true;

                case SQL_C_TYPE_TIME:
                    if (bytes.Length < sizeof(SqlTimeStruct)) return FailLength(out sqlState, out message);
                    SqlTimeStruct ts = MemoryMarshal.Read<SqlTimeStruct>(bytes);
                    DateTime timeVal = new(1899, 12, 30, ts.Hour, ts.Minute, ts.Second);
                    owned = OwnedVariant.FromDate(timeVal.ToOADate());
                    return true;

                case SQL_C_TYPE_TIMESTAMP:
                    if (bytes.Length < sizeof(SqlTimestampStruct)) return FailLength(out sqlState, out message);
                    SqlTimestampStruct tss = MemoryMarshal.Read<SqlTimestampStruct>(bytes);
                    if (tss.Fraction >= 1_000_000_000u)
                    {
                        sqlState = "22007";
                        message = $"Invalid SQL_TIMESTAMP_STRUCT Fraction {tss.Fraction} (must be 0..999999999 nanoseconds).";
                        return false;
                    }
                    DateTime tsVal = new DateTime(tss.Year, tss.Month, tss.Day, tss.Hour, tss.Minute, tss.Second)
                        .AddTicks(tss.Fraction / 100);
                    owned = OwnedVariant.FromDate(tsVal.ToOADate());
                    return true;

                case SQL_C_GUID:
                    if (bytes.Length < 16) return FailLength(out sqlState, out message);
                    Guid g = new(bytes[..16]);
                    owned = OwnedVariant.FromText("{" + g.ToString("D").ToUpperInvariant() + "}");
                    return true;

                case SQL_C_WCHAR:
                    if ((bytes.Length & 1) != 0)
                    {
                        sqlState = "22003";
                        message = $"Odd byte length {bytes.Length} is invalid for SQL_C_WCHAR.";
                        return false;
                    }
                    return TryConvertTextToSqlParameter(new string(MemoryMarshal.Cast<byte, char>(bytes)), sqlParamType, out owned, out sqlState, out message);

                case SQL_C_CHAR:
                    return TryConvertTextToSqlParameter(DecodeCp1252(bytes), sqlParamType, out owned, out sqlState, out message);

                case SQL_C_BINARY:
                    owned = CreateOwnedByteArrayVariant(bytes);
                    return true;

                default:
                    sqlState = "07006";
                    message = $"Unsupported parameter C data type {cType}.";
                    return false;
            }
        }
        catch (ArgumentOutOfRangeException ex)
        {
            sqlState = "22007";
            message = $"Invalid datetime parameter value: {ex.Message}";
            return false;
        }
    }

    private static OwnedVariant CreateOwnedByteArrayVariant(ReadOnlySpan<byte> bytes)
    {
        nint psa = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
        try
        {
            if (!bytes.IsEmpty)
            {
                void* dst = SafeArrays.ElementPointer(psa, 0);
                bytes.CopyTo(new Span<byte>(dst, bytes.Length));
            }
            return OwnedVariant.TakeArray(psa, VarType.UI1);
        }
        catch
        {
            using OwnedVariant cleanup = OwnedVariant.TakeArray(psa, VarType.UI1);
            throw;
        }
    }

    private static bool TryConvertTextToSqlParameter(
        string text,
        short sqlParamType,
        out OwnedVariant? owned,
        out string sqlState,
        out string message)
    {
        owned = null;
        sqlState = "00000";
        message = string.Empty;

        switch (sqlParamType)
        {
            case SQL_INTEGER:
                if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i4))
                {
                    return FailCast(text, "SQL_INTEGER", out sqlState, out message);
                }
                owned = OwnedVariant.FromInt32(i4);
                return true;

            case SQL_SMALLINT:
                if (!short.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out short i2))
                {
                    return FailCast(text, "SQL_SMALLINT", out sqlState, out message);
                }
                owned = OwnedVariant.FromInt16(i2);
                return true;

            case SQL_TINYINT:
                if (!byte.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte u1))
                {
                    return FailCast(text, "SQL_TINYINT", out sqlState, out message);
                }
                owned = OwnedVariant.FromByte(u1);
                return true;

            case SQL_BIGINT:
                if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long i8))
                {
                    return FailCast(text, "SQL_BIGINT", out sqlState, out message);
                }
                owned = OwnedVariant.FromInt64(i8);
                return true;

            case SQL_REAL:
                if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float r4))
                {
                    return FailCast(text, "SQL_REAL", out sqlState, out message);
                }
                owned = OwnedVariant.FromSingle(r4);
                return true;

            case SQL_DOUBLE:
            case SQL_FLOAT:
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double r8))
                {
                    return FailCast(text, "SQL_DOUBLE", out sqlState, out message);
                }
                owned = OwnedVariant.FromDouble(r8);
                return true;

            case SQL_DECIMAL:
            case SQL_NUMERIC:
                if (!decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal dec))
                {
                    return FailCast(text, "SQL_DECIMAL", out sqlState, out message);
                }
                owned = OwnedVariant.FromDecimal(DecimalValue.FromDecimal(dec));
                return true;

            case SQL_BIT:
                if (text is "1" or "-1" || text.Equals("true", StringComparison.OrdinalIgnoreCase))
                {
                    owned = OwnedVariant.FromBoolean(true);
                    return true;
                }
                if (text is "0" || text.Equals("false", StringComparison.OrdinalIgnoreCase))
                {
                    owned = OwnedVariant.FromBoolean(false);
                    return true;
                }
                return FailCast(text, "SQL_BIT", out sqlState, out message);

            case SQL_TYPE_DATE:
            case SQL_TYPE_TIME:
            case SQL_TYPE_TIMESTAMP:
                if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dt))
                {
                    sqlState = "22007";
                    message = $"Invalid datetime format '{text}'.";
                    return false;
                }
                owned = OwnedVariant.FromDate(dt.ToOADate());
                return true;

            default:
                // Preserve exact UTF-16 code units (including any embedded NULs!).
                owned = OwnedVariant.FromBstrBytes(MemoryMarshal.AsBytes(text.AsSpan()));
                return true;
        }
    }

    private static bool FailLength(out string sqlState, out string message)
    {
        sqlState = "HY090";
        message = "Invalid parameter data byte length for fixed-size C type.";
        return false;
    }

    private static bool FailCast(string text, string targetName, out string sqlState, out string message)
    {
        sqlState = "22018";
        message = $"Invalid character value '{text}' for cast specification to {targetName}.";
        return false;
    }

    private static OdbcTransferOutcome WriteFixed<T>(
        T value,
        nint targetDataPtr,
        nint targetLenPtr,
        nint targetIndPtr,
        bool fractionalTruncated)
        where T : unmanaged
    {
        if (targetDataPtr != 0)
        {
            *(T*)targetDataPtr = value;
        }
        WriteLengthAndIndicator(sizeof(T), targetLenPtr, targetIndPtr);
        return fractionalTruncated
            ? OdbcTransferOutcome.Warning("01S07", "Fractional truncation.")
            : OdbcTransferOutcome.Success;
    }

    private static void WriteLengthAndIndicator(nint byteLength, nint targetLenPtr, nint targetIndPtr)
    {
        if (targetLenPtr != 0)
        {
            *(nint*)targetLenPtr = byteLength;
        }
        // ODBC 3.8: when SQL_DESC_INDICATOR_PTR is distinct from SQL_DESC_OCTET_LENGTH_PTR,
        // non-NULL indicator is 0 (only SQL_NULL_DATA = -1 is written for NULL).
        if (targetIndPtr != 0 && targetIndPtr != targetLenPtr)
        {
            *(nint*)targetIndPtr = 0;
        }
    }

    private static OdbcTransferOutcome WriteWideBytesBounded(
        ReadOnlySpan<byte> utf16Bytes,
        nint targetDataPtr,
        nint bufferLength,
        nint targetLenPtr,
        nint targetIndPtr)
    {
        WriteLengthAndIndicator(utf16Bytes.Length, targetLenPtr, targetIndPtr);
        if (targetDataPtr == 0)
        {
            return OdbcTransferOutcome.Success;
        }
        if (bufferLength < sizeof(ushort))
        {
            // Buffer cannot hold even the 2-byte UTF-16LE NUL terminator.
            return OdbcTransferOutcome.Warning("01004", "String data, right truncated.");
        }

        int capBytes = (int)Math.Min(bufferLength, int.MaxValue);
        int maxPayloadBytes = ((capBytes / sizeof(ushort)) - 1) * sizeof(ushort);
        int copyBytes = Math.Min(utf16Bytes.Length, maxPayloadBytes);
        if (copyBytes > 0)
        {
            utf16Bytes[..copyBytes].CopyTo(new Span<byte>((void*)targetDataPtr, copyBytes));
        }
        *(ushort*)(targetDataPtr + copyBytes) = 0;

        return copyBytes < utf16Bytes.Length
            ? OdbcTransferOutcome.Warning("01004", "String data, right truncated.")
            : OdbcTransferOutcome.Success;
    }

    private static OdbcTransferOutcome WriteAnsiBytesBounded(
        ReadOnlySpan<byte> ansiBytes,
        nint targetDataPtr,
        nint bufferLength,
        nint targetLenPtr,
        nint targetIndPtr)
    {
        WriteLengthAndIndicator(ansiBytes.Length, targetLenPtr, targetIndPtr);
        if (targetDataPtr == 0)
        {
            return OdbcTransferOutcome.Success;
        }
        if (bufferLength < 1)
        {
            return OdbcTransferOutcome.Warning("01004", "String data, right truncated.");
        }

        int capBytes = (int)Math.Min(bufferLength, int.MaxValue);
        int maxPayloadBytes = capBytes - 1;
        int copyBytes = Math.Min(ansiBytes.Length, maxPayloadBytes);
        if (copyBytes > 0)
        {
            ansiBytes[..copyBytes].CopyTo(new Span<byte>((void*)targetDataPtr, copyBytes));
        }
        *(byte*)(targetDataPtr + copyBytes) = 0;

        return copyBytes < ansiBytes.Length
            ? OdbcTransferOutcome.Warning("01004", "String data, right truncated.")
            : OdbcTransferOutcome.Success;
    }

    private static OdbcTransferOutcome WriteBinaryBytesBounded(
        ReadOnlySpan<byte> rawBytes,
        nint targetDataPtr,
        nint bufferLength,
        nint targetLenPtr,
        nint targetIndPtr)
    {
        WriteLengthAndIndicator(rawBytes.Length, targetLenPtr, targetIndPtr);
        if (targetDataPtr == 0)
        {
            return OdbcTransferOutcome.Success;
        }
        if (bufferLength <= 0)
        {
            return rawBytes.Length > 0
                ? OdbcTransferOutcome.Warning("01004", "Binary data, right truncated.")
                : OdbcTransferOutcome.Success;
        }

        int capBytes = (int)Math.Min(bufferLength, int.MaxValue);
        int copyBytes = Math.Min(rawBytes.Length, capBytes);
        if (copyBytes > 0)
        {
            rawBytes[..copyBytes].CopyTo(new Span<byte>((void*)targetDataPtr, copyBytes));
        }

        return copyBytes < rawBytes.Length
            ? OdbcTransferOutcome.Warning("01004", "Binary data, right truncated.")
            : OdbcTransferOutcome.Success;
    }

    private static bool TryExtractInt64(in NativeVariant value, out long result, out bool fractionalTruncated, out bool overflow)
    {
        result = 0;
        fractionalTruncated = false;
        overflow = false;
        switch ((VarType)value.Vt)
        {
            case VarType.UI1:
                result = (byte)value.Int64;
                return true;
            case VarType.I2:
                result = (short)value.Int64;
                return true;
            case VarType.I4:
                result = (int)value.Int64;
                return true;
            case VarType.I8:
                result = value.Int64;
                return true;
            case VarType.Bool:
                result = (short)value.Int64 != 0 ? 1 : 0;
                return true;
            case VarType.R4:
                {
                    float f = BitConverter.Int32BitsToSingle((int)value.Int64);
                    if (!float.IsFinite(f) || f < long.MinValue || f >= 9223372036854775808.0)
                    {
                        overflow = true;
                        return true;
                    }
                    double trunc = Math.Truncate(f);
                    fractionalTruncated = trunc != f;
                    result = (long)trunc;
                    return true;
                }
            case VarType.R8:
                {
                    double d = value.Double;
                    if (!double.IsFinite(d) || d < long.MinValue || d >= 9223372036854775808.0)
                    {
                        overflow = true;
                        return true;
                    }
                    double trunc = Math.Truncate(d);
                    fractionalTruncated = trunc != d;
                    result = (long)trunc;
                    return true;
                }
            case VarType.Currency:
                {
                    decimal cur = decimal.FromOACurrency(value.Int64);
                    decimal trunc = decimal.Truncate(cur);
                    fractionalTruncated = trunc != cur;
                    result = (long)trunc;
                    return true;
                }
            case VarType.Decimal:
                {
                    decimal dec = OwnedVariant.ReadDecimal(value).ToDecimal();
                    decimal trunc = decimal.Truncate(dec);
                    if (trunc < long.MinValue || trunc > long.MaxValue)
                    {
                        overflow = true;
                        return true;
                    }
                    fractionalTruncated = trunc != dec;
                    result = (long)trunc;
                    return true;
                }
            case VarType.Bstr:
                {
                    string s = ReadBstrText(value.Pointer);
                    if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out result))
                    {
                        return true;
                    }
                    if (decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal dec))
                    {
                        decimal trunc = decimal.Truncate(dec);
                        if (trunc < long.MinValue || trunc > long.MaxValue)
                        {
                            overflow = true;
                            return true;
                        }
                        fractionalTruncated = trunc != dec;
                        result = (long)trunc;
                        return true;
                    }
                    return false;
                }
            default:
                return false;
        }
    }

    private static bool TryExtractUInt64(in NativeVariant value, out ulong result, out bool fractionalTruncated, out bool overflow)
    {
        result = 0;
        fractionalTruncated = false;
        overflow = false;
        if (!TryExtractInt64(value, out long signed, out fractionalTruncated, out overflow))
        {
            return false;
        }
        if (overflow || signed < 0)
        {
            overflow = true;
            return true;
        }
        result = (ulong)signed;
        return true;
    }

    private static bool TryExtractBit(in NativeVariant value, out byte result)
    {
        result = 0;
        switch ((VarType)value.Vt)
        {
            case VarType.Bool:
                result = (short)value.Int64 != 0 ? (byte)1 : (byte)0;
                return true;
            case VarType.UI1:
                result = (byte)value.Int64 != 0 ? (byte)1 : (byte)0;
                return true;
            case VarType.I2:
                result = (short)value.Int64 != 0 ? (byte)1 : (byte)0;
                return true;
            case VarType.I4:
                result = (int)value.Int64 != 0 ? (byte)1 : (byte)0;
                return true;
            case VarType.I8:
                result = value.Int64 != 0 ? (byte)1 : (byte)0;
                return true;
            case VarType.R4:
                result = BitConverter.Int32BitsToSingle((int)value.Int64) != 0f ? (byte)1 : (byte)0;
                return true;
            case VarType.R8:
                result = value.Double != 0.0 ? (byte)1 : (byte)0;
                return true;
            case VarType.Bstr:
                {
                    string s = ReadBstrText(value.Pointer).Trim();
                    if (s is "1" or "-1" || s.Equals("true", StringComparison.OrdinalIgnoreCase))
                    {
                        result = 1;
                        return true;
                    }
                    if (s is "0" || s.Equals("false", StringComparison.OrdinalIgnoreCase))
                    {
                        result = 0;
                        return true;
                    }
                    return false;
                }
            default:
                return false;
        }
    }

    private static bool TryExtractDouble(in NativeVariant value, out double result)
    {
        result = 0;
        switch ((VarType)value.Vt)
        {
            case VarType.UI1: result = (byte)value.Int64; return true;
            case VarType.I2: result = (short)value.Int64; return true;
            case VarType.I4: result = (int)value.Int64; return true;
            case VarType.I8: result = value.Int64; return true;
            case VarType.Bool: result = (short)value.Int64 != 0 ? 1.0 : 0.0; return true;
            case VarType.R4: result = BitConverter.Int32BitsToSingle((int)value.Int64); return true;
            case VarType.R8: result = value.Double; return true;
            case VarType.Currency: result = (double)decimal.FromOACurrency(value.Int64); return true;
            case VarType.Decimal: result = (double)OwnedVariant.ReadDecimal(value).ToDecimal(); return true;
            case VarType.Bstr:
                return double.TryParse(ReadBstrText(value.Pointer), NumberStyles.Float, CultureInfo.InvariantCulture, out result);
            default:
                return false;
        }
    }

    private static bool TryExtractDecimal(in NativeVariant value, out decimal result, out bool overflow)
    {
        result = 0m;
        overflow = false;
        try
        {
            switch ((VarType)value.Vt)
            {
                case VarType.UI1: result = (byte)value.Int64; return true;
                case VarType.I2: result = (short)value.Int64; return true;
                case VarType.I4: result = (int)value.Int64; return true;
                case VarType.I8: result = value.Int64; return true;
                case VarType.Bool: result = (short)value.Int64 != 0 ? 1m : 0m; return true;
                case VarType.R4: result = (decimal)BitConverter.Int32BitsToSingle((int)value.Int64); return true;
                case VarType.R8: result = (decimal)value.Double; return true;
                case VarType.Currency: result = decimal.FromOACurrency(value.Int64); return true;
                case VarType.Decimal: result = OwnedVariant.ReadDecimal(value).ToDecimal(); return true;
                case VarType.Bstr:
                    return decimal.TryParse(ReadBstrText(value.Pointer), NumberStyles.Number, CultureInfo.InvariantCulture, out result);
                default:
                    return false;
            }
        }
        catch (OverflowException)
        {
            overflow = true;
            return false;
        }
    }

    private static bool TryExtractDateTime(in NativeVariant value, out DateTime result)
    {
        result = default;
        try
        {
            switch ((VarType)value.Vt)
            {
                case VarType.Date:
                case VarType.R8:
                    result = DateTime.FromOADate(value.Double);
                    return true;
                case VarType.Bstr:
                    return DateTime.TryParse(ReadBstrText(value.Pointer), CultureInfo.InvariantCulture, DateTimeStyles.None, out result);
                default:
                    return false;
            }
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool TryExtractGuid(in NativeVariant value, out Guid result)
    {
        result = Guid.Empty;
        switch ((VarType)value.Vt)
        {
            case VarType.Array | VarType.UI1:
                if (TryExtractSafeArrayBytes(value.Pointer, out byte[] raw) && raw.Length == 16)
                {
                    result = new Guid(raw);
                    return true;
                }
                return false;

            case VarType.Bstr:
                {
                    string text = ReadBstrText(value.Pointer).Trim();
                    if (text.Length >= 8 &&
                        text.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase) &&
                        text[^1] == '}')
                    {
                        text = text[6..^1].Trim();
                    }
                    return Guid.TryParse(text, out result);
                }

            default:
                return false;
        }
    }

    private static bool TryExtractWideBytes(in NativeVariant value, OdbcColumnMetadata column, out byte[] utf16Bytes)
    {
        if ((VarType)value.Vt == VarType.Bstr)
        {
            if (value.Pointer == 0)
            {
                utf16Bytes = [];
                return true;
            }
            ReadOnlySpan<byte> rawBstr = Bstrs.Bytes(value.Pointer);
            // Preserve exact UTF-16LE bytes (including embedded NULs!).
            utf16Bytes = rawBstr.ToArray();
            return true;
        }

        if (!TryFormatAsString(value, column, out string formatted))
        {
            utf16Bytes = [];
            return false;
        }
        utf16Bytes = MemoryMarshal.AsBytes(formatted.AsSpan()).ToArray();
        return true;
    }

    private static bool TryExtractAnsiBytes(in NativeVariant value, OdbcColumnMetadata column, out byte[] ansiBytes)
    {
        if ((VarType)value.Vt == VarType.Bstr)
        {
            if (value.Pointer == 0)
            {
                ansiBytes = [];
                return true;
            }
            ReadOnlySpan<char> chars = Bstrs.Chars(value.Pointer);
            ansiBytes = EncodeCp1252(chars);
            return true;
        }

        if (!TryFormatAsString(value, column, out string formatted))
        {
            ansiBytes = [];
            return false;
        }
        ansiBytes = EncodeCp1252(formatted.AsSpan());
        return true;
    }

    private static bool TryFormatAsString(in NativeVariant value, OdbcColumnMetadata column, out string text)
    {
        switch ((VarType)value.Vt)
        {
            case VarType.Bstr:
                text = ReadBstrText(value.Pointer);
                return true;
            case VarType.UI1:
                text = ((byte)value.Int64).ToString(CultureInfo.InvariantCulture);
                return true;
            case VarType.I2:
                text = ((short)value.Int64).ToString(CultureInfo.InvariantCulture);
                return true;
            case VarType.I4:
                text = ((int)value.Int64).ToString(CultureInfo.InvariantCulture);
                return true;
            case VarType.I8:
                text = value.Int64.ToString(CultureInfo.InvariantCulture);
                return true;
            case VarType.Bool:
                text = (short)value.Int64 != 0 ? "1" : "0";
                return true;
            case VarType.R4:
                text = BitConverter.Int32BitsToSingle((int)value.Int64).ToString("R", CultureInfo.InvariantCulture);
                return true;
            case VarType.R8:
                text = value.Double.ToString("R", CultureInfo.InvariantCulture);
                return true;
            case VarType.Currency:
                text = decimal.FromOACurrency(value.Int64).ToString(CultureInfo.InvariantCulture);
                return true;
            case VarType.Decimal:
                text = OwnedVariant.ReadDecimal(value).ToDecimal().ToString(CultureInfo.InvariantCulture);
                return true;
            case VarType.Date:
                text = DateTime.FromOADate(value.Double).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                return true;
            case VarType.Array | VarType.UI1:
                if (!TryExtractSafeArrayBytes(value.Pointer, out byte[] bytes))
                {
                    text = string.Empty;
                    return false;
                }
                if (column.ConciseType == SQL_GUID && bytes.Length == 16)
                {
                    text = "{" + new Guid(bytes).ToString("D").ToUpperInvariant() + "}";
                    return true;
                }
                text = Convert.ToHexString(bytes);
                return true;
            default:
                text = string.Empty;
                return false;
        }
    }

    private static bool TryExtractBinaryBytes(in NativeVariant value, out byte[] bytes)
    {
        switch ((VarType)value.Vt)
        {
            case VarType.Array | VarType.UI1:
                return TryExtractSafeArrayBytes(value.Pointer, out bytes);

            case VarType.Bstr:
                bytes = value.Pointer == 0 ? [] : Bstrs.Bytes(value.Pointer).ToArray();
                return true;

            case VarType.UI1:
                bytes = [(byte)value.Int64];
                return true;

            case VarType.I2:
                bytes = BitConverter.GetBytes((short)value.Int64);
                return true;

            case VarType.I4:
                bytes = BitConverter.GetBytes((int)value.Int64);
                return true;

            case VarType.I8:
                bytes = BitConverter.GetBytes(value.Int64);
                return true;

            case VarType.R4:
                bytes = BitConverter.GetBytes(BitConverter.Int32BitsToSingle((int)value.Int64));
                return true;

            case VarType.R8:
                bytes = BitConverter.GetBytes(value.Double);
                return true;

            case VarType.Bool:
                bytes = [(short)value.Int64 != 0 ? (byte)1 : (byte)0];
                return true;

            default:
                bytes = [];
                return false;
        }
    }

    private static bool TryExtractSafeArrayBytes(nint psa, out byte[] bytes)
    {
        if (psa == 0)
        {
            bytes = [];
            return true;
        }
        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
        if (shape.Length != 1)
        {
            bytes = [];
            return false;
        }
        int lower = shape[0].Lower;
        int count = shape[0].Count;
        if (count == 0)
        {
            bytes = [];
            return true;
        }
        void* data = SafeArrays.ElementPointer(psa, lower);
        bytes = new ReadOnlySpan<byte>(data, count).ToArray();
        return true;
    }

    private static string ReadBstrText(nint bstr) =>
        bstr == 0 ? string.Empty : Bstrs.Chars(bstr).ToString();
}
