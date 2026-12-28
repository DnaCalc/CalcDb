using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CalcDb.Com.Odbc;

/// <summary>
/// Provenance marker for <c>W-L6/manager-handles-descriptors</c> (<c>qpjx</c>; II-14 §§31–35; II-16 §23–24;
/// A-02 <c>R-ODBC-1</c>: <c>ODBC-LOAD</c>, <c>ODBC-ABI</c>, <c>ODBC-CLIENT</c>).
/// Keeps direct-driver constructed-model verification strictly distinct from live <c>odbc32.dll</c> Driver Manager
/// and unchanged-client runtime qualification.
/// </summary>
internal enum OdbcVerificationLane : byte
{
    /// <summary>Direct x64 driver entry-point / function-table verification without <c>odbc32.dll</c> Driver Manager mediation.</summary>
    DirectDriverConstructedModel = 1,

    /// <summary>Observed live Windows x64 <c>odbc32.dll</c> Driver Manager run (reserved for <c>R-ODBC-1</c> native capture).</summary>
    ObservedDriverManager = 2,

    /// <summary>Observed unchanged application client through its actual runtime and Driver Manager (reserved for <c>ODBC-CLIENT</c>).</summary>
    ObservedClientRuntime = 3,
}

/// <summary>
/// Driver provenance snapshot exposed for diagnostics and honesty checks (II-14 §§31, 35; A-02 <c>R-ODBC-1</c>):
/// proves the active driver is CalcDb's own ODBC 3.8 driver over shared <c>CalcDb.Storage</c>/<c>CalcDb.Catalog</c>/<c>CalcDb.Isam</c>
/// (never <c>ACEODBC.DLL</c>, never OLE DB, never DAO/ADO forwarding) and records whether a live Driver Manager was observed.
/// </summary>
internal sealed record OdbcDriverIdentity(
    string DriverName,
    string DriverVersion,
    string DriverOdbcVersion,
    string DbmsName,
    string DbmsVersion,
    OdbcVerificationLane VerificationLane,
    bool UsesUnicodeEntryPoints)
{
    public bool IsObservedDriverManager => VerificationLane != OdbcVerificationLane.DirectDriverConstructedModel;

    public static OdbcDriverIdentity DefaultDirectModel { get; } = new(
        DriverName: "CalcDb.dll",
        DriverVersion: "04.00.0000",
        DriverOdbcVersion: "03.80",
        DbmsName: "CalcDb Jet/ACE",
        DbmsVersion: "04.00.0000",
        VerificationLane: OdbcVerificationLane.DirectDriverConstructedModel,
        UsesUnicodeEntryPoints: true);
}

/// <summary>
/// Windows x64 ODBC 3.8 ABI width manifest (II-14 §32 Figure F-178; Windows SDK <c>10.0.26100.0\um\sqltypes.h</c>;
/// A-02 <c>R-ODBC-1</c> <c>ODBC-ABI</c>, <c>T-PLAT-58</c>, <c>T-INT-02/03</c>).
/// </summary>
internal readonly record struct OdbcAbiManifest(
    string TargetPlatform,
    int SqlHandleSize,
    int SqlLenSize,
    int SqlULenSize,
    int SqlSetPosIRowSize,
    int SqlWCharSize,
    int SqlReturnSize,
    int SqlSmallIntSize,
    int SqlUSmallIntSize,
    int SqlIntegerSize,
    int SqlUIntegerSize,
    int SqlPointerSize,
    int SqlDateStructSize,
    int SqlTimeStructSize,
    int SqlTimestampStructSize,
    int SqlNumericStructSize)
{
    public static unsafe OdbcAbiManifest WindowsX64 => new(
        TargetPlatform: "win-x64",
        SqlHandleSize: sizeof(nint),
        SqlLenSize: sizeof(nint),
        SqlULenSize: sizeof(nuint),
        SqlSetPosIRowSize: sizeof(nuint),
        SqlWCharSize: sizeof(ushort),
        SqlReturnSize: sizeof(short),
        SqlSmallIntSize: sizeof(short),
        SqlUSmallIntSize: sizeof(ushort),
        SqlIntegerSize: sizeof(int),
        SqlUIntegerSize: sizeof(uint),
        SqlPointerSize: sizeof(nint),
        SqlDateStructSize: sizeof(SqlDateStruct),
        SqlTimeStructSize: sizeof(SqlTimeStruct),
        SqlTimestampStructSize: sizeof(SqlTimestampStruct),
        SqlNumericStructSize: sizeof(SqlNumericStruct));
}

/// <summary><c>SQL_DATE_STRUCT</c> (<c>sqltypes.h</c> lines 162–170; 6 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct SqlDateStruct
{
    public short Year;
    public ushort Month;
    public ushort Day;
}

/// <summary><c>SQL_TIME_STRUCT</c> (<c>sqltypes.h</c> lines 173–181; 6 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct SqlTimeStruct
{
    public ushort Hour;
    public ushort Minute;
    public ushort Second;
}

/// <summary><c>SQL_TIMESTAMP_STRUCT</c> (<c>sqltypes.h</c> lines 184–196; 16 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct SqlTimestampStruct
{
    public short Year;
    public ushort Month;
    public ushort Day;
    public ushort Hour;
    public ushort Minute;
    public ushort Second;
    public uint Fraction;
}

/// <summary>
/// <c>SQL_NUMERIC_STRUCT</c> (<c>sqltypes.h</c> lines 272–279; II-14 §32; 19 bytes).
/// <see cref="Sign"/> is <c>1</c> for positive/zero and <c>0</c> for negative — distinct from Automation <c>DECIMAL</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal unsafe struct SqlNumericStruct
{
    public byte Precision;
    public sbyte Scale;
    public byte Sign;
    public fixed byte Val[16];

    /// <summary>
    /// Converts a .NET <see cref="decimal"/> into an exact <see cref="SqlNumericStruct"/> using shared numeric meaning
    /// (II-14 §32 witness: <c>-12.34</c> yields precision 4, scale 2, sign 0, little-endian magnitude <c>D2 04 ...</c>).
    /// </summary>
    public static SqlNumericStruct FromDecimal(decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);

        uint lo = unchecked((uint)bits[0]);
        uint mid = unchecked((uint)bits[1]);
        uint hi = unchecked((uint)bits[2]);
        int flags = bits[3];
        byte scale = (byte)((flags >> 16) & 0x7F);
        bool isNegative = (flags & unchecked((int)0x80000000)) != 0;

        // Compute minimal significant decimal precision (at least scale + 1 when fractional, or 1 for 0).
        UInt128 magnitude = ((UInt128)hi << 64) | ((UInt128)mid << 32) | lo;
        int digits = 0;
        UInt128 temp = magnitude;
        while (temp > 0)
        {
            temp /= 10;
            digits++;
        }
        int precision = Math.Max(Math.Max(digits, 1), scale);

        SqlNumericStruct result = default;
        result.Precision = (byte)precision;
        result.Scale = (sbyte)scale;
        result.Sign = (isNegative && magnitude != 0) ? (byte)0 : (byte)1;

        for (int i = 0; i < 4; i++)
        {
            result.Val[i] = (byte)(lo >> (i * 8));
            result.Val[4 + i] = (byte)(mid >> (i * 8));
            result.Val[8 + i] = (byte)(hi >> (i * 8));
            result.Val[12 + i] = 0;
        }
        return result;
    }

    /// <summary>
    /// Converts a .NET <see cref="decimal"/> into a <see cref="SqlNumericStruct"/> using explicit target precision
    /// and scale (ODBC 3.8 ARD <c>SQL_DESC_PRECISION</c>/<c>SQL_DESC_SCALE</c>), reporting fractional truncation
    /// (<c>01S07</c>) or overflow (<c>22003</c>).
    /// </summary>
    public static bool TryFromDecimalScaled(
        decimal value,
        byte targetPrecision,
        sbyte targetScale,
        out SqlNumericStruct result,
        out bool fractionalTruncated)
    {
        result = default;
        fractionalTruncated = false;

        if (targetPrecision == 0 || targetPrecision > 38 || targetScale < 0 || targetScale > 28)
        {
            return false;
        }

        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        uint lo = unchecked((uint)bits[0]);
        uint mid = unchecked((uint)bits[1]);
        uint hi = unchecked((uint)bits[2]);
        int flags = bits[3];
        int srcScale = (flags >> 16) & 0x7F;
        bool isNegative = (flags & unchecked((int)0x80000000)) != 0;

        UInt128 magnitude = ((UInt128)hi << 64) | ((UInt128)mid << 32) | lo;

        if (targetScale < srcScale)
        {
            int drop = srcScale - targetScale;
            for (int i = 0; i < drop; i++)
            {
                if (magnitude % 10 != 0)
                {
                    fractionalTruncated = true;
                }
                magnitude /= 10;
            }
        }
        else if (targetScale > srcScale)
        {
            int add = targetScale - srcScale;
            for (int i = 0; i < add; i++)
            {
                if (magnitude > UInt128.MaxValue / 10)
                {
                    return false;
                }
                magnitude *= 10;
            }
        }

        // Count significant digits against targetPrecision.
        int digits = 0;
        UInt128 temp = magnitude;
        while (temp > 0)
        {
            temp /= 10;
            digits++;
        }
        if (digits > targetPrecision)
        {
            return false;
        }

        result.Precision = targetPrecision;
        result.Scale = targetScale;
        result.Sign = (isNegative && magnitude != 0) ? (byte)0 : (byte)1;

        UInt128 rem = magnitude;
        for (int i = 0; i < 16; i++)
        {
            result.Val[i] = (byte)(rem & 0xFF);
            rem >>= 8;
        }
        return true;
    }

    /// <summary>Converts an ODBC <see cref="SqlNumericStruct"/> back into a .NET <see cref="decimal"/>.</summary>
    public readonly bool TryToDecimal(out decimal value)
    {
        value = 0m;
        if (Scale < 0 || Scale > 28)
        {
            return false;
        }
        // Bytes 12..15 must be zero for 96-bit .NET decimal range.
        for (int i = 12; i < 16; i++)
        {
            if (Val[i] != 0)
            {
                return false;
            }
        }

        uint lo = (uint)Val[0] | ((uint)Val[1] << 8) | ((uint)Val[2] << 16) | ((uint)Val[3] << 24);
        uint mid = (uint)Val[4] | ((uint)Val[5] << 8) | ((uint)Val[6] << 16) | ((uint)Val[7] << 24);
        uint hi = (uint)Val[8] | ((uint)Val[9] << 8) | ((uint)Val[10] << 16) | ((uint)Val[11] << 24);
        bool isNegative = Sign == 0 && (lo != 0 || mid != 0 || hi != 0);
        value = new decimal((int)lo, (int)mid, (int)hi, isNegative, (byte)Scale);
        return true;
    }
}

/// <summary>
/// Checked Windows x64 row-wise / column-wise buffer address calculation (II-14 §32 Figure F-179;
/// A-02 <c>R-ODBC-1</c> <c>ODBC-ABI</c>/<c>ODBC-ARRAY</c>, <c>T-PLAT-59</c>).
/// Preserves the invariant that a null unbound pointer stays unbound (<c>0</c>) even with a nonzero binding offset,
/// and rejects address overflow before any memory access.
/// </summary>
internal static class OdbcBufferAddressing
{
    /// <summary>
    /// Computes <c>basePtr + bindOffset + rowIndex * elementStride</c> with checked 64-bit arithmetic.
    /// Returns <see langword="true"/> with <paramref name="address"/> = <c>0</c> when <paramref name="basePtr"/> is <c>0</c>
    /// (unbound slot stays unbound regardless of <paramref name="bindOffset"/> or <paramref name="rowIndex"/>).
    /// Returns <see langword="false"/> on overflow or negative resulting address.
    /// </summary>
    public static bool TryComputeCellAddress(
        nint basePtr,
        nint bindOffset,
        nuint rowIndex,
        nuint elementStride,
        out nint address)
    {
        if (basePtr == 0)
        {
            address = 0;
            return true;
        }

        try
        {
            checked
            {
                ulong rowDelta = rowIndex * elementStride;
                if (rowDelta > (ulong)long.MaxValue)
                {
                    address = 0;
                    return false;
                }

                long shifted = (long)basePtr + (long)bindOffset;
                long finalAddr = shifted + (long)rowDelta;
                if (finalAddr <= 0)
                {
                    address = 0;
                    return false;
                }

                address = (nint)finalAddr;
                return true;
            }
        }
        catch (OverflowException)
        {
            address = 0;
            return false;
        }
    }
}

/// <summary>
/// Exact Windows SDK <c>10.0.26100.0</c> (<c>sql.h</c>, <c>sqlext.h</c>, <c>sqlucode.h</c>, <c>sqltypes.h</c>)
/// ODBC 3.8 constants for the Windows x64 ABI.
/// </summary>
internal static class OdbcAbiConstants
{
    // Return codes (sql.h lines 51-65)
    public const short SQL_SUCCESS = 0;
    public const short SQL_SUCCESS_WITH_INFO = 1;
    public const short SQL_STILL_EXECUTING = 2;
    public const short SQL_NEED_DATA = 99;
    public const short SQL_NO_DATA = 100;
    public const short SQL_PARAM_DATA_AVAILABLE = 101;
    public const short SQL_ERROR = -1;
    public const short SQL_INVALID_HANDLE = -2;

    // Special length/indicator values (sql.h lines 46-47, 71; sqlext.h lines 604, 663)
    public const nint SQL_NULL_DATA = -1;
    public const nint SQL_DATA_AT_EXEC = -2;
    public const int SQL_NTS = -3;
    public const nint SQL_NO_TOTAL = -4;
    public const nint SQL_DEFAULT_PARAM = -5;
    public const nint SQL_LEN_DATA_AT_EXEC_OFFSET = -100;

    /// <summary>Matches Windows SDK <c>SQL_LEN_DATA_AT_EXEC(length) = (-(length) + SQL_LEN_DATA_AT_EXEC_OFFSET)</c>.</summary>
    public static nint SqlLenDataAtExec(nint length) => checked(-length + SQL_LEN_DATA_AT_EXEC_OFFSET);

    // Fetch orientations (sql.h lines 287-294; sqlext.h line 1806)
    public const short SQL_FETCH_NEXT = 1;
    public const short SQL_FETCH_FIRST = 2;
    public const short SQL_FETCH_LAST = 3;
    public const short SQL_FETCH_PRIOR = 4;
    public const short SQL_FETCH_ABSOLUTE = 5;
    public const short SQL_FETCH_RELATIVE = 6;
    public const short SQL_FETCH_BOOKMARK = 8;

    // SQLEndTran completion types (sql.h lines 296-298)
    public const short SQL_COMMIT = 0;
    public const short SQL_ROLLBACK = 1;

    // Row status / operation values (sqlext.h lines 1809-1818)
    public const ushort SQL_ROW_SUCCESS = 0;
    public const ushort SQL_ROW_DELETED = 1;
    public const ushort SQL_ROW_UPDATED = 2;
    public const ushort SQL_ROW_NOROW = 3;
    public const ushort SQL_ROW_ADDED = 4;
    public const ushort SQL_ROW_ERROR = 5;
    public const ushort SQL_ROW_SUCCESS_WITH_INFO = 6;
    public const ushort SQL_ROW_PROCEED = 0;
    public const ushort SQL_ROW_IGNORE = 1;

    // Parameter status / operation values (sqlext.h lines 1823-1830)
    public const ushort SQL_PARAM_SUCCESS = 0;
    public const ushort SQL_PARAM_DIAG_UNAVAILABLE = 1;
    public const ushort SQL_PARAM_ERROR = 5;
    public const ushort SQL_PARAM_SUCCESS_WITH_INFO = 6;
    public const ushort SQL_PARAM_UNUSED = 7;
    public const ushort SQL_PARAM_PROCEED = 0;
    public const ushort SQL_PARAM_IGNORE = 1;

    // Updatability / searchability metadata codes (sqlext.h lines 649-651; sql.h)
    public const short SQL_ATTR_READONLY = 0;
    public const short SQL_ATTR_WRITE = 1;
    public const short SQL_ATTR_READWRITE_UNKNOWN = 2;
    public const short SQL_UNSEARCHABLE = 0;
    public const short SQL_LIKE_ONLY = 1;
    public const short SQL_ALL_EXCEPT_LIKE = 2;
    public const short SQL_SEARCHABLE = 3;

    // ODBC 2.x SQLColAttributeW aliases (sqlext.h)
    public const ushort SQL_COLUMN_COUNT = 0;
    public const ushort SQL_COLUMN_NAME = 1;
    public const ushort SQL_COLUMN_TYPE = 2;
    public const ushort SQL_COLUMN_LENGTH = 3;
    public const ushort SQL_COLUMN_PRECISION = 4;
    public const ushort SQL_COLUMN_SCALE = 5;
    public const ushort SQL_COLUMN_NULLABLE = 7;

    // Handle types (sql.h lines 86-89, 310)
    public const short SQL_HANDLE_ENV = 1;
    public const short SQL_HANDLE_DBC = 2;
    public const short SQL_HANDLE_STMT = 3;
    public const short SQL_HANDLE_DESC = 4;
    public const nint SQL_NULL_HANDLE = 0;

    // Environment attributes (sql.h line 94; sqlext.h lines 63-91)
    public const int SQL_ATTR_ODBC_VERSION = 200;
    public const int SQL_ATTR_CONNECTION_POOLING = 201;
    public const int SQL_ATTR_CP_MATCH = 202;
    public const int SQL_ATTR_OUTPUT_NTS = 10001;

    public const uint SQL_OV_ODBC2 = 2;
    public const uint SQL_OV_ODBC3 = 3;
    public const uint SQL_OV_ODBC3_80 = 380;

    public const uint SQL_CP_OFF = 0;
    public const uint SQL_CP_ONE_PER_DRIVER = 1;
    public const uint SQL_CP_ONE_PER_HENV = 2;
    public const uint SQL_CP_DRIVER_AWARE = 3;
    public const uint SQL_CP_STRICT_MATCH = 0;
    public const uint SQL_CP_RELAXED_MATCH = 1;

    // Boolean values (sql.h lines 244-245)
    public const short SQL_FALSE = 0;
    public const short SQL_TRUE = 1;

    // Length indicators for Set/Get*Attr (sqlext.h lines 296-300)
    public const int SQL_IS_POINTER = -4;
    public const int SQL_IS_UINTEGER = -5;
    public const int SQL_IS_INTEGER = -6;
    public const int SQL_IS_USMALLINT = -7;
    public const int SQL_IS_SMALLINT = -8;

    // Connection attributes (sql.h lines 99-100; sqlext.h lines 95-155, 128)
    public const int SQL_ATTR_ACCESS_MODE = 101;
    public const int SQL_ATTR_AUTOCOMMIT = 102;
    public const int SQL_ATTR_LOGIN_TIMEOUT = 103;
    public const int SQL_ATTR_TXN_ISOLATION = 108;
    public const int SQL_ATTR_CURRENT_CATALOG = 109;
    public const int SQL_ATTR_ODBC_CURSORS = 110;
    public const int SQL_ATTR_CONNECTION_TIMEOUT = 113;
    public const int SQL_ATTR_DISCONNECT_BEHAVIOR = 114;
    public const int SQL_ATTR_ANSI_APP = 115;
    public const int SQL_ATTR_RESET_CONNECTION = 116;
    public const int SQL_ATTR_ASYNC_DBC_FUNCTIONS_ENABLE = 117;
    public const int SQL_ATTR_CONNECTION_DEAD = 1209;
    public const int SQL_ATTR_AUTO_IPD = 10001;
    public const int SQL_ATTR_METADATA_ID = 10014;

    // Connection attribute option values (sqlext.h lines 170-226)
    public const uint SQL_MODE_READ_WRITE = 0;
    public const uint SQL_MODE_READ_ONLY = 1;
    public const uint SQL_AUTOCOMMIT_OFF = 0;
    public const uint SQL_AUTOCOMMIT_ON = 1;
    public const uint SQL_LOGIN_TIMEOUT_DEFAULT = 15;
    public const uint SQL_CUR_USE_IF_NEEDED = 0;
    public const uint SQL_CUR_USE_ODBC = 1;
    public const uint SQL_CUR_USE_DRIVER = 2;
    public const int SQL_CD_FALSE = 0;
    public const int SQL_CD_TRUE = 1;
    public const uint SQL_ASYNC_DBC_ENABLE_OFF = 0;
    public const uint SQL_ASYNC_DBC_ENABLE_ON = 1;

    // SQLDriverConnect completion flags (sqlext.h lines 1781-1784)
    public const ushort SQL_DRIVER_NOPROMPT = 0;
    public const ushort SQL_DRIVER_COMPLETE = 1;
    public const ushort SQL_DRIVER_PROMPT = 2;
    public const ushort SQL_DRIVER_COMPLETE_REQUIRED = 3;

    // Statement attributes (sql.h lines 105-110; sqlext.h lines 230-274)
    public const int SQL_ATTR_QUERY_TIMEOUT = 0;
    public const int SQL_ATTR_MAX_ROWS = 1;
    public const int SQL_ATTR_NOSCAN = 2;
    public const int SQL_ATTR_MAX_LENGTH = 3;
    public const int SQL_ATTR_ASYNC_ENABLE = 4;
    public const int SQL_ATTR_ROW_BIND_TYPE = 5;
    public const int SQL_ATTR_CURSOR_TYPE = 6;
    public const int SQL_ATTR_CONCURRENCY = 7;
    public const int SQL_ATTR_KEYSET_SIZE = 8;
    public const int SQL_ATTR_SIMULATE_CURSOR = 10;
    public const int SQL_ATTR_RETRIEVE_DATA = 11;
    public const int SQL_ATTR_USE_BOOKMARKS = 12;
    public const int SQL_ATTR_ROW_NUMBER = 14;
    public const int SQL_ATTR_ENABLE_AUTO_IPD = 15;
    public const int SQL_ATTR_FETCH_BOOKMARK_PTR = 16;
    public const int SQL_ATTR_PARAM_BIND_OFFSET_PTR = 17;
    public const int SQL_ATTR_PARAM_BIND_TYPE = 18;
    public const int SQL_ATTR_PARAM_OPERATION_PTR = 19;
    public const int SQL_ATTR_PARAM_STATUS_PTR = 20;
    public const int SQL_ATTR_PARAMS_PROCESSED_PTR = 21;
    public const int SQL_ATTR_PARAMSET_SIZE = 22;
    public const int SQL_ATTR_ROW_BIND_OFFSET_PTR = 23;
    public const int SQL_ATTR_ROW_OPERATION_PTR = 24;
    public const int SQL_ATTR_ROW_STATUS_PTR = 25;
    public const int SQL_ATTR_ROWS_FETCHED_PTR = 26;
    public const int SQL_ATTR_ROW_ARRAY_SIZE = 27;
    public const int SQL_ATTR_APP_ROW_DESC = 10010;
    public const int SQL_ATTR_APP_PARAM_DESC = 10011;
    public const int SQL_ATTR_IMP_ROW_DESC = 10012;
    public const int SQL_ATTR_IMP_PARAM_DESC = 10013;
    public const int SQL_ATTR_CURSOR_SCROLLABLE = -1;
    public const int SQL_ATTR_CURSOR_SENSITIVITY = -2;

    // Statement option values (sql.h lines 115-116, 211-213; sqlext.h lines 305-370)
    public const uint SQL_NONSCROLLABLE = 0;
    public const uint SQL_SCROLLABLE = 1;
    public const uint SQL_UNSPECIFIED = 0;
    public const uint SQL_INSENSITIVE = 1;
    public const uint SQL_SENSITIVE = 2;
    public const uint SQL_BIND_BY_COLUMN = 0;
    public const uint SQL_PARAM_BIND_BY_COLUMN = 0;
    public const uint SQL_CURSOR_FORWARD_ONLY = 0;
    public const uint SQL_CURSOR_KEYSET_DRIVEN = 1;
    public const uint SQL_CURSOR_DYNAMIC = 2;
    public const uint SQL_CURSOR_STATIC = 3;
    public const uint SQL_CONCUR_READ_ONLY = 1;
    public const uint SQL_CONCUR_LOCK = 2;
    public const uint SQL_CONCUR_ROWVER = 3;
    public const uint SQL_CONCUR_VALUES = 4;
    public const uint SQL_ASYNC_ENABLE_OFF = 0;
    public const uint SQL_ASYNC_ENABLE_ON = 1;
    public const uint SQL_NOSCAN_OFF = 0;
    public const uint SQL_NOSCAN_ON = 1;
    public const uint SQL_RD_OFF = 0;
    public const uint SQL_RD_ON = 1;
    public const uint SQL_UB_OFF = 0;
    public const uint SQL_UB_FIXED = 1;
    public const uint SQL_UB_VARIABLE = 2;
    public const uint SQL_SC_NON_UNIQUE = 0;
    public const uint SQL_SC_TRY_UNIQUE = 1;
    public const uint SQL_SC_UNIQUE = 2;

    // SQLFreeStmt options (sql.h lines 279-282)
    public const ushort SQL_CLOSE = 0;
    public const ushort SQL_DROP = 1;
    public const ushort SQL_UNBIND = 2;
    public const ushort SQL_RESET_PARAMS = 3;

    // Descriptor field identifiers (sql.h lines 121-134; sqlext.h lines 375-405, 622-640)
    public const short SQL_DESC_COUNT = 1001;
    public const short SQL_DESC_TYPE = 1002;
    public const short SQL_DESC_LENGTH = 1003;
    public const short SQL_DESC_OCTET_LENGTH_PTR = 1004;
    public const short SQL_DESC_PRECISION = 1005;
    public const short SQL_DESC_SCALE = 1006;
    public const short SQL_DESC_DATETIME_INTERVAL_CODE = 1007;
    public const short SQL_DESC_NULLABLE = 1008;
    public const short SQL_DESC_INDICATOR_PTR = 1009;
    public const short SQL_DESC_DATA_PTR = 1010;
    public const short SQL_DESC_NAME = 1011;
    public const short SQL_DESC_UNNAMED = 1012;
    public const short SQL_DESC_OCTET_LENGTH = 1013;
    public const short SQL_DESC_ALLOC_TYPE = 1099;

    public const short SQL_DESC_CONCISE_TYPE = 2;       // SQL_COLUMN_TYPE
    public const short SQL_DESC_DISPLAY_SIZE = 6;       // SQL_COLUMN_DISPLAY_SIZE
    public const short SQL_DESC_UNSIGNED = 8;           // SQL_COLUMN_UNSIGNED
    public const short SQL_DESC_FIXED_PREC_SCALE = 9;   // SQL_COLUMN_MONEY
    public const short SQL_DESC_UPDATABLE = 10;         // SQL_COLUMN_UPDATABLE
    public const short SQL_DESC_AUTO_UNIQUE_VALUE = 11; // SQL_COLUMN_AUTO_INCREMENT
    public const short SQL_DESC_CASE_SENSITIVE = 12;    // SQL_COLUMN_CASE_SENSITIVE
    public const short SQL_DESC_SEARCHABLE = 13;        // SQL_COLUMN_SEARCHABLE
    public const short SQL_DESC_TYPE_NAME = 14;         // SQL_COLUMN_TYPE_NAME
    public const short SQL_DESC_TABLE_NAME = 15;        // SQL_COLUMN_TABLE_NAME
    public const short SQL_DESC_SCHEMA_NAME = 16;       // SQL_COLUMN_OWNER_NAME
    public const short SQL_DESC_CATALOG_NAME = 17;      // SQL_COLUMN_QUALIFIER_NAME
    public const short SQL_DESC_LABEL = 18;             // SQL_COLUMN_LABEL
    public const short SQL_DESC_ARRAY_SIZE = 20;
    public const short SQL_DESC_ARRAY_STATUS_PTR = 21;
    public const short SQL_DESC_BASE_COLUMN_NAME = 22;
    public const short SQL_DESC_BASE_TABLE_NAME = 23;
    public const short SQL_DESC_BIND_OFFSET_PTR = 24;
    public const short SQL_DESC_BIND_TYPE = 25;
    public const short SQL_DESC_DATETIME_INTERVAL_PRECISION = 26;
    public const short SQL_DESC_NUM_PREC_RADIX = 32;
    public const short SQL_DESC_PARAMETER_TYPE = 33;
    public const short SQL_DESC_ROWS_PROCESSED_PTR = 34;

    // Descriptor constants (sql.h lines 249-275; sqlext.h lines 1854-1859)
    public const short SQL_DESC_ALLOC_AUTO = 1;
    public const short SQL_DESC_ALLOC_USER = 2;
    public const short SQL_NO_NULLS = 0;
    public const short SQL_NULLABLE = 1;
    public const short SQL_NULLABLE_UNKNOWN = 2;
    public const short SQL_NAMED = 0;
    public const short SQL_UNNAMED = 1;
    public const short SQL_PARAM_TYPE_UNKNOWN = 0;
    public const short SQL_PARAM_INPUT = 1;
    public const short SQL_PARAM_INPUT_OUTPUT = 2;
    public const short SQL_RESULT_COL = 3;
    public const short SQL_PARAM_OUTPUT = 4;
    public const short SQL_RETURN_VALUE = 5;

    // SQL and C data types (sql.h lines 188-240; sqlext.h lines 417-559; sqlucode.h lines 27-30)
    public const short SQL_UNKNOWN_TYPE = 0;
    public const short SQL_CHAR = 1;
    public const short SQL_NUMERIC = 2;
    public const short SQL_DECIMAL = 3;
    public const short SQL_INTEGER = 4;
    public const short SQL_SMALLINT = 5;
    public const short SQL_FLOAT = 6;
    public const short SQL_REAL = 7;
    public const short SQL_DOUBLE = 8;
    public const short SQL_DATETIME = 9;
    public const short SQL_INTERVAL = 10;
    public const short SQL_VARCHAR = 12;
    public const short SQL_TYPE_DATE = 91;
    public const short SQL_TYPE_TIME = 92;
    public const short SQL_TYPE_TIMESTAMP = 93;
    public const short SQL_DEFAULT = 99;
    public const short SQL_ARD_TYPE = -99;
    public const short SQL_APD_TYPE = -100;
    public const short SQL_LONGVARCHAR = -1;
    public const short SQL_BINARY = -2;
    public const short SQL_VARBINARY = -3;
    public const short SQL_LONGVARBINARY = -4;
    public const short SQL_BIGINT = -5;
    public const short SQL_TINYINT = -6;
    public const short SQL_BIT = -7;
    public const short SQL_WCHAR = -8;
    public const short SQL_WVARCHAR = -9;
    public const short SQL_WLONGVARCHAR = -10;
    public const short SQL_GUID = -11;

    public const short SQL_C_CHAR = SQL_CHAR;
    public const short SQL_C_WCHAR = SQL_WCHAR;
    public const short SQL_C_LONG = SQL_INTEGER;
    public const short SQL_C_SHORT = SQL_SMALLINT;
    public const short SQL_C_FLOAT = SQL_REAL;
    public const short SQL_C_DOUBLE = SQL_DOUBLE;
    public const short SQL_C_NUMERIC = SQL_NUMERIC;
    public const short SQL_C_DEFAULT = SQL_DEFAULT;
    public const short SQL_C_TYPE_DATE = SQL_TYPE_DATE;
    public const short SQL_C_TYPE_TIME = SQL_TYPE_TIME;
    public const short SQL_C_TYPE_TIMESTAMP = SQL_TYPE_TIMESTAMP;
    public const short SQL_C_BINARY = SQL_BINARY;
    public const short SQL_C_BIT = SQL_BIT;
    public const short SQL_C_TINYINT = SQL_TINYINT;
    public const short SQL_C_GUID = SQL_GUID;
    public const short SQL_C_SLONG = SQL_C_LONG - 20;      // -16
    public const short SQL_C_ULONG = SQL_C_LONG - 22;      // -18
    public const short SQL_C_SSHORT = SQL_C_SHORT - 20;    // -15
    public const short SQL_C_USHORT = SQL_C_SHORT - 22;    // -17
    public const short SQL_C_SBIGINT = SQL_BIGINT - 20;    // -25
    public const short SQL_C_UBIGINT = SQL_BIGINT - 22;    // -27
    public const short SQL_C_STINYINT = SQL_TINYINT - 20;  // -26
    public const short SQL_C_UTINYINT = SQL_TINYINT - 22;  // -28

    // Datetime and interval subcodes (sql.h lines 237-239; sqlext.h lines 436-462)
    public const short SQL_CODE_DATE = 1;
    public const short SQL_CODE_TIME = 2;
    public const short SQL_CODE_TIMESTAMP = 3;

    public const short SQL_CODE_YEAR = 1;
    public const short SQL_CODE_MONTH = 2;
    public const short SQL_CODE_DAY = 3;
    public const short SQL_CODE_HOUR = 4;
    public const short SQL_CODE_MINUTE = 5;
    public const short SQL_CODE_SECOND = 6;
    public const short SQL_CODE_YEAR_TO_MONTH = 7;
    public const short SQL_CODE_DAY_TO_HOUR = 8;
    public const short SQL_CODE_DAY_TO_MINUTE = 9;
    public const short SQL_CODE_DAY_TO_SECOND = 10;
    public const short SQL_CODE_HOUR_TO_MINUTE = 11;
    public const short SQL_CODE_HOUR_TO_SECOND = 12;
    public const short SQL_CODE_MINUTE_TO_SECOND = 13;

    public const short SQL_INTERVAL_YEAR = 101;
    public const short SQL_INTERVAL_MINUTE_TO_SECOND = 113;

    // Diagnostic fields (sql.h lines 139-150; sqlext.h lines 411-413, 597-600)
    public const short SQL_DIAG_RETURNCODE = 1;
    public const short SQL_DIAG_NUMBER = 2;
    public const short SQL_DIAG_ROW_COUNT = 3;
    public const short SQL_DIAG_SQLSTATE = 4;
    public const short SQL_DIAG_NATIVE = 5;
    public const short SQL_DIAG_MESSAGE_TEXT = 6;
    public const short SQL_DIAG_DYNAMIC_FUNCTION = 7;
    public const short SQL_DIAG_CLASS_ORIGIN = 8;
    public const short SQL_DIAG_SUBCLASS_ORIGIN = 9;
    public const short SQL_DIAG_CONNECTION_NAME = 10;
    public const short SQL_DIAG_SERVER_NAME = 11;
    public const short SQL_DIAG_DYNAMIC_FUNCTION_CODE = 12;
    public const short SQL_DIAG_CURSOR_ROW_COUNT = -1249;
    public const short SQL_DIAG_ROW_NUMBER = -1248;
    public const short SQL_DIAG_COLUMN_NUMBER = -1247;

    public const nint SQL_NO_ROW_NUMBER = -1;
    public const int SQL_NO_COLUMN_NUMBER = -1;
    public const nint SQL_ROW_NUMBER_UNKNOWN = -2;
    public const int SQL_COLUMN_NUMBER_UNKNOWN = -2;
    public const int SQL_DIAG_UNKNOWN_STATEMENT = 0;

    // SQL_DIAG_DYNAMIC_FUNCTION_CODE values (sql.h lines 155-184)
    public const int SQL_DIAG_ALTER_TABLE = 4;
    public const int SQL_DIAG_CREATE_INDEX = -1;
    public const int SQL_DIAG_CREATE_TABLE = 77;
    public const int SQL_DIAG_CREATE_VIEW = 84;
    public const int SQL_DIAG_DELETE_WHERE = 19;
    public const int SQL_DIAG_DROP_INDEX = -2;
    public const int SQL_DIAG_DROP_TABLE = 32;
    public const int SQL_DIAG_DROP_VIEW = 36;
    public const int SQL_DIAG_INSERT = 50;
    public const int SQL_DIAG_SELECT_CURSOR = 85;
    public const int SQL_DIAG_UPDATE_WHERE = 82;

    // SQLGetInfo types (sql.h lines 430-500; sqlext.h lines 770-875, 2135)
    public const ushort SQL_MAX_DRIVER_CONNECTIONS = 0;
    public const ushort SQL_MAX_CONCURRENT_ACTIVITIES = 1;
    public const ushort SQL_DATA_SOURCE_NAME = 2;
    public const ushort SQL_DRIVER_NAME = 6;
    public const ushort SQL_DRIVER_VER = 7;
    public const ushort SQL_FETCH_DIRECTION = 8;
    public const ushort SQL_SERVER_NAME = 13;
    public const ushort SQL_SEARCH_PATTERN_ESCAPE = 14;
    public const ushort SQL_DATABASE_NAME = 16;
    public const ushort SQL_DBMS_NAME = 17;
    public const ushort SQL_DBMS_VER = 18;
    public const ushort SQL_ACCESSIBLE_TABLES = 19;
    public const ushort SQL_ACCESSIBLE_PROCEDURES = 20;
    public const ushort SQL_CURSOR_COMMIT_BEHAVIOR = 23;
    public const ushort SQL_CURSOR_ROLLBACK_BEHAVIOR = 24;
    public const ushort SQL_DATA_SOURCE_READ_ONLY = 25;
    public const ushort SQL_DEFAULT_TXN_ISOLATION = 26;
    public const ushort SQL_IDENTIFIER_CASE = 28;
    public const ushort SQL_IDENTIFIER_QUOTE_CHAR = 29;
    public const ushort SQL_MAX_COLUMN_NAME_LEN = 30;
    public const ushort SQL_MAX_CURSOR_NAME_LEN = 31;
    public const ushort SQL_MAX_SCHEMA_NAME_LEN = 32;
    public const ushort SQL_MAX_CATALOG_NAME_LEN = 34;
    public const ushort SQL_MAX_TABLE_NAME_LEN = 35;
    public const ushort SQL_SCROLL_CONCURRENCY = 43;
    public const ushort SQL_TXN_CAPABLE = 46;
    public const ushort SQL_USER_NAME = 47;
    public const ushort SQL_TXN_ISOLATION_OPTION = 72;
    public const ushort SQL_INTEGRITY = 73;
    public const ushort SQL_DRIVER_ODBC_VER = 77;
    public const ushort SQL_GETDATA_EXTENSIONS = 81;
    public const ushort SQL_NULL_COLLATION = 85;
    public const ushort SQL_XOPEN_CLI_YEAR = 10000;
    public const ushort SQL_CURSOR_SENSITIVITY = 10001;
    public const ushort SQL_DESCRIBE_PARAMETER = 10002;
    public const ushort SQL_CATALOG_NAME = 10003;
    public const ushort SQL_MAX_IDENTIFIER_LEN = 10005;
    public const ushort SQL_ASYNC_MODE = 10021;

    // SQLGetInfo bitmasks / option codes (sql.h lines 534-601; sqlext.h lines 1290-1291)
    public const uint SQL_AM_NONE = 0;
    public const ushort SQL_CB_DELETE = 0;
    public const ushort SQL_CB_CLOSE = 1;
    public const ushort SQL_CB_PRESERVE = 2;
    public const uint SQL_FD_FETCH_NEXT = 0x00000001;
    public const uint SQL_FD_FETCH_FIRST = 0x00000002;
    public const uint SQL_FD_FETCH_LAST = 0x00000004;
    public const uint SQL_FD_FETCH_PRIOR = 0x00000008;
    public const uint SQL_FD_FETCH_ABSOLUTE = 0x00000010;
    public const uint SQL_FD_FETCH_RELATIVE = 0x00000020;
    public const uint SQL_GD_ANY_COLUMN = 0x00000001;
    public const uint SQL_GD_ANY_ORDER = 0x00000002;
    public const uint SQL_GD_BLOCK = 0x00000004;
    public const uint SQL_GD_BOUND = 0x00000008;
    public const ushort SQL_IC_MIXED = 4;
    public const uint SQL_SCCO_READ_ONLY = 0x00000001;
    public const ushort SQL_TC_NONE = 0;
    public const ushort SQL_TC_DML = 1;
    public const ushort SQL_TC_ALL = 2;
    public const ushort SQL_TC_DDL_COMMIT = 3;
    public const ushort SQL_TC_DDL_IGNORE = 4;
    public const uint SQL_TXN_READ_UNCOMMITTED = 0x00000001;
    public const uint SQL_TXN_READ_COMMITTED = 0x00000002;
    public const uint SQL_TXN_REPEATABLE_READ = 0x00000004;
    public const uint SQL_TXN_SERIALIZABLE = 0x00000008;
    public const ushort SQL_NC_HIGH = 0;
    public const ushort SQL_NC_LOW = 1;

    // SQLGetFunctions IDs (sql.h lines 339-426; sqlext.h lines 721, 744-745)
    public const ushort SQL_API_ALL_FUNCTIONS = 0;
    public const int SQL_API_ALL_FUNCTIONS_SIZE = 100;
    public const ushort SQL_API_ODBC3_ALL_FUNCTIONS = 999;
    public const int SQL_API_ODBC3_ALL_FUNCTIONS_SIZE = 250;
    public const ushort SQL_API_SQLALLOCHANDLE = 1001;
    public const ushort SQL_API_SQLBINDCOL = 4;
    public const ushort SQL_API_SQLBINDPARAMETER = 72;
    public const ushort SQL_API_SQLBULKOPERATIONS = 24;
    public const ushort SQL_API_SQLCANCEL = 5;
    public const ushort SQL_API_SQLCANCELHANDLE = 1550;
    public const ushort SQL_API_SQLCLOSECURSOR = 1003;
    public const ushort SQL_API_SQLCOLATTRIBUTE = 6;
    public const ushort SQL_API_SQLCOLUMNS = 40;
    public const ushort SQL_API_SQLCONNECT = 7;
    public const ushort SQL_API_SQLCOPYDESC = 1004;
    public const ushort SQL_API_SQLDESCRIBECOL = 8;
    public const ushort SQL_API_SQLDESCRIBEPARAM = 58;
    public const ushort SQL_API_SQLDISCONNECT = 9;
    public const ushort SQL_API_SQLDRIVERCONNECT = 41;
    public const ushort SQL_API_SQLENDTRAN = 1005;
    public const ushort SQL_API_SQLEXECDIRECT = 11;
    public const ushort SQL_API_SQLEXECUTE = 12;
    public const ushort SQL_API_SQLFETCH = 13;
    public const ushort SQL_API_SQLFETCHSCROLL = 1021;
    public const ushort SQL_API_SQLFOREIGNKEYS = 60;
    public const ushort SQL_API_SQLFREEHANDLE = 1006;
    public const ushort SQL_API_SQLFREESTMT = 16;
    public const ushort SQL_API_SQLGETCONNECTATTR = 1007;
    public const ushort SQL_API_SQLGETDATA = 43;
    public const ushort SQL_API_SQLGETDESCFIELD = 1008;
    public const ushort SQL_API_SQLGETDESCREC = 1009;
    public const ushort SQL_API_SQLGETDIAGFIELD = 1010;
    public const ushort SQL_API_SQLGETDIAGREC = 1011;
    public const ushort SQL_API_SQLGETENVATTR = 1012;
    public const ushort SQL_API_SQLGETFUNCTIONS = 44;
    public const ushort SQL_API_SQLGETINFO = 45;
    public const ushort SQL_API_SQLGETSTMTATTR = 1014;
    public const ushort SQL_API_SQLGETTYPEINFO = 47;
    public const ushort SQL_API_SQLMORERESULTS = 61;
    public const ushort SQL_API_SQLNUMPARAMS = 63;
    public const ushort SQL_API_SQLNUMRESULTCOLS = 18;
    public const ushort SQL_API_SQLPARAMDATA = 48;
    public const ushort SQL_API_SQLPREPARE = 19;
    public const ushort SQL_API_SQLPRIMARYKEYS = 65;
    public const ushort SQL_API_SQLPROCEDURECOLUMNS = 66;
    public const ushort SQL_API_SQLPROCEDURES = 67;
    public const ushort SQL_API_SQLPUTDATA = 49;
    public const ushort SQL_API_SQLROWCOUNT = 20;
    public const ushort SQL_API_SQLSETCONNECTATTR = 1016;
    public const ushort SQL_API_SQLSETDESCFIELD = 1017;
    public const ushort SQL_API_SQLSETDESCREC = 1018;
    public const ushort SQL_API_SQLSETENVATTR = 1019;
    public const ushort SQL_API_SQLSETPOS = 68;
    public const ushort SQL_API_SQLSETSTMTATTR = 1020;
    public const ushort SQL_API_SQLSPECIALCOLUMNS = 52;
    public const ushort SQL_API_SQLSTATISTICS = 53;
    public const ushort SQL_API_SQLTABLES = 54;

    // Catalog & SQLSetPos constants (sql.h, sqlext.h)
    public const short SQL_ALL_TYPES = 0;

    public const ushort SQL_INDEX_UNIQUE = 0;
    public const ushort SQL_INDEX_ALL = 1;
    public const ushort SQL_QUICK = 0;
    public const ushort SQL_ENSURE = 1;
    public const short SQL_TABLE_STAT = 0;
    public const short SQL_INDEX_CLUSTERED = 1;
    public const short SQL_INDEX_HASHED = 2;
    public const short SQL_INDEX_OTHER = 3;

    public const ushort SQL_BEST_ROWID = 1;
    public const ushort SQL_ROWVER = 2;
    public const ushort SQL_SCOPE_CURROW = 0;
    public const ushort SQL_SCOPE_TRANSACTION = 1;
    public const ushort SQL_SCOPE_SESSION = 2;
    public const short SQL_PC_UNKNOWN = 0;
    public const short SQL_PC_NOT_PSEUDO = 1;
    public const short SQL_PC_PSEUDO = 2;

    public const short SQL_PT_UNKNOWN = 0;
    public const short SQL_PT_PROCEDURE = 1;
    public const short SQL_PT_FUNCTION = 2;

    public const ushort SQL_POSITION = 0;
    public const ushort SQL_REFRESH = 1;
    public const ushort SQL_UPDATE = 2;
    public const ushort SQL_DELETE = 3;
    public const ushort SQL_LOCK_NO_CHANGE = 0;
    public const ushort SQL_LOCK_EXCLUSIVE = 1;
    public const ushort SQL_LOCK_UNLOCK = 2;

    /// <summary>Reads a caller-supplied <c>SQLWCHAR*</c> string using either <see cref="SQL_NTS"/> or an explicit character length.</summary>
    public static unsafe bool TryReadUnicodeChars(ushort* ptr, int charLength, out string text)
    {
        if (ptr is null)
        {
            text = string.Empty;
            return charLength is 0 or SQL_NTS;
        }
        if (charLength == SQL_NTS)
        {
            text = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((char*)ptr).ToString();
            return true;
        }
        if (charLength < 0)
        {
            text = string.Empty;
            return false;
        }
        text = new string((char*)ptr, 0, charLength);
        return true;
    }

    /// <summary>Reads a caller-supplied <c>SQLWCHAR*</c> string using either <see cref="SQL_NTS"/> or an explicit byte length.</summary>
    public static unsafe bool TryReadUnicodeBytes(void* ptr, int byteLength, out string text)
    {
        if (ptr is null)
        {
            text = string.Empty;
            return byteLength is 0 or SQL_NTS;
        }
        if (byteLength == SQL_NTS)
        {
            text = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((char*)ptr).ToString();
            return true;
        }
        if (byteLength < 0)
        {
            text = string.Empty;
            return false;
        }
        int charCount = byteLength / sizeof(ushort);
        ReadOnlySpan<char> chars = new((char*)ptr, charCount);
        int nulIndex = chars.IndexOf('\0');
        if (nulIndex >= 0)
        {
            chars = chars[..nulIndex];
        }
        text = chars.ToString();
        return true;
    }

    /// <summary>
    /// Writes a UTF-16LE string into a buffer whose capacity and output length are expressed in <b>characters</b>
    /// (e.g., <c>SQLGetDiagRecW</c>, <c>SQLGetDescRecW</c>, <c>SQLDriverConnectW</c>).
    /// Never writes past <paramref name="bufferChars"/>; returns <see langword="true"/> when truncated.
    /// </summary>
    public static unsafe bool WriteUnicodeChars(
        string value,
        ushort* buffer,
        short bufferChars,
        short* outChars)
    {
        int totalChars = value.Length;
        if (outChars is not null)
        {
            *outChars = (short)Math.Min(totalChars, short.MaxValue);
        }
        if (buffer is null)
        {
            return false;
        }
        if (bufferChars <= 0)
        {
            return totalChars > 0;
        }

        int maxCopy = Math.Min(totalChars, bufferChars - 1);
        if (maxCopy > 0)
        {
            value.AsSpan(0, maxCopy).CopyTo(new Span<char>(buffer, bufferChars));
        }
        buffer[maxCopy] = 0;
        return maxCopy < totalChars;
    }

    /// <summary>
    /// Writes a UTF-16LE string into a buffer whose capacity and output length are expressed in <b>bytes</b>
    /// (e.g., <c>SQLGetDiagFieldW</c>, <c>SQLGetInfoW</c>, <c>SQLGetDescFieldW</c>, <c>SQLGetConnectAttrW</c>).
    /// Never writes past <paramref name="bufferBytes"/>; returns <see langword="true"/> when truncated.
    /// </summary>
    public static unsafe bool WriteUnicodeBytes(
        string value,
        void* buffer,
        int bufferBytes,
        int* outBytes)
    {
        int totalBytes = checked(value.Length * sizeof(ushort));
        if (outBytes is not null)
        {
            *outBytes = totalBytes;
        }
        if (buffer is null)
        {
            return false;
        }
        if (bufferBytes < sizeof(ushort))
        {
            return totalBytes > 0;
        }

        int capacityChars = bufferBytes / sizeof(ushort);
        int maxCopyChars = Math.Min(value.Length, capacityChars - 1);
        ushort* dst = (ushort*)buffer;
        if (maxCopyChars > 0)
        {
            value.AsSpan(0, maxCopyChars).CopyTo(new Span<char>(dst, capacityChars));
        }
        dst[maxCopyChars] = 0;
        return maxCopyChars < value.Length;
    }

    /// <summary>Byte-unit <c>SQLSMALLINT*</c> overload for <c>SQLGetInfoW</c> and <c>SQLGetDiagFieldW</c>.</summary>
    public static unsafe bool WriteUnicodeBytesSmallInt(
        string value,
        void* buffer,
        short bufferBytes,
        short* outBytes)
    {
        int written = 0;
        bool truncated = WriteUnicodeBytes(value, buffer, bufferBytes, &written);
        if (outBytes is not null)
        {
            *outBytes = (short)Math.Min(written, short.MaxValue);
        }
        return truncated;
    }

    /// <summary>Writes a 5-character SQLSTATE plus NUL terminator (6 <c>SQLWCHAR</c>s).</summary>
    public static unsafe void WriteSqlState(string sqlState, ushort* buffer)
    {
        if (buffer is null)
        {
            return;
        }
        ReadOnlySpan<char> src = sqlState.Length >= 5 ? sqlState.AsSpan(0, 5) : "HY000".AsSpan();
        for (int i = 0; i < 5; i++)
        {
            buffer[i] = src[i];
        }
        buffer[5] = 0;
    }

    /// <summary>Checked x64 narrowing of a <c>SQLPOINTER</c> carrying a <c>SQLUINTEGER</c> scalar value.</summary>
    public static unsafe bool TryReadUIntValue(void* valuePtr, out uint value)
    {
        nuint raw = (nuint)valuePtr;
        if (raw > uint.MaxValue)
        {
            value = 0;
            return false;
        }
        value = (uint)raw;
        return true;
    }

    /// <summary>Checked x64 narrowing of a <c>SQLPOINTER</c> carrying a signed <c>SQLINTEGER</c> scalar value.</summary>
    public static unsafe bool TryReadIntValue(void* valuePtr, out int value)
    {
        nint raw = (nint)valuePtr;
        if (raw is < int.MinValue or > int.MaxValue)
        {
            value = 0;
            return false;
        }
        value = (int)raw;
        return true;
    }

    /// <summary>Checked x64 narrowing of a <c>SQLPOINTER</c> carrying a signed <c>SQLSMALLINT</c> scalar value.</summary>
    public static unsafe bool TryReadSmallIntValue(void* valuePtr, out short value)
    {
        nint raw = (nint)valuePtr;
        if (raw is < short.MinValue or > short.MaxValue)
        {
            value = 0;
            return false;
        }
        value = (short)raw;
        return true;
    }
}
