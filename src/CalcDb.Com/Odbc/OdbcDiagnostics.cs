using static CalcDb.Com.Odbc.OdbcAbiConstants;

namespace CalcDb.Com.Odbc;

/// <summary>
/// One immutable ODBC 3.8 diagnostic status record owned by a handle's <see cref="OdbcDiagnosticArea"/>
/// (II-14 §35; A-02 <c>R-ODBC-1</c> <c>ODBC-DIAG</c>).
/// </summary>
internal sealed record OdbcDiagnosticRecord(
    string SqlState,
    int NativeError,
    string MessageText,
    nint RowNumber,
    int ColumnNumber,
    string ClassOrigin,
    string SubclassOrigin,
    string ConnectionName,
    string ServerName,
    long Sequence)
{
    public bool IsWarning => SqlState.Length >= 2 && SqlState[0] == '0' && SqlState[1] == '1';

    public static OdbcDiagnosticRecord Create(
        string sqlState,
        int nativeError,
        string message,
        long sequence,
        nint rowNumber = SQL_NO_ROW_NUMBER,
        int columnNumber = SQL_NO_COLUMN_NUMBER,
        string connectionName = "",
        string serverName = "")
    {
        string normalized = sqlState.Length == 5 ? sqlState : "HY000";
        (string classOrigin, string subclassOrigin) = ClassifyOrigins(normalized);
        string formatted = message.StartsWith("[CalcDb]", StringComparison.Ordinal)
            ? message
            : $"[CalcDb][ODBC Driver] {message}";
        return new OdbcDiagnosticRecord(
            SqlState: normalized,
            NativeError: nativeError,
            MessageText: formatted,
            RowNumber: rowNumber,
            ColumnNumber: columnNumber,
            ClassOrigin: classOrigin,
            SubclassOrigin: subclassOrigin,
            ConnectionName: connectionName,
            ServerName: serverName,
            Sequence: sequence);
    }

    private static (string ClassOrigin, string SubclassOrigin) ClassifyOrigins(string sqlState)
    {
        ReadOnlySpan<char> cls = sqlState.AsSpan(0, 2);
        if (cls.SequenceEqual("IM"))
        {
            return ("ODBC 3.0", "ODBC 3.0");
        }

        // Standard ISO/IEC 9075 SQLSTATE classes; ODBC-specific subclasses (starting with S/T/C or HY0xx extensions)
        // carry ODBC 3.0 subclass origin per ODBC 3.8 SQLGetDiagField documentation.
        bool isIsoClass =
            cls.SequenceEqual("01") ||
            cls.SequenceEqual("07") ||
            cls.SequenceEqual("08") ||
            cls.SequenceEqual("21") ||
            cls.SequenceEqual("22") ||
            cls.SequenceEqual("23") ||
            cls.SequenceEqual("24") ||
            cls.SequenceEqual("25") ||
            cls.SequenceEqual("28") ||
            cls.SequenceEqual("34") ||
            cls.SequenceEqual("3C") ||
            cls.SequenceEqual("3D") ||
            cls.SequenceEqual("3F") ||
            cls.SequenceEqual("40") ||
            cls.SequenceEqual("42") ||
            cls.SequenceEqual("44") ||
            cls.SequenceEqual("HY");

        if (!isIsoClass)
        {
            return ("ODBC 3.0", "ODBC 3.0");
        }

        // ODBC-defined subclasses (e.g., 01S02, HYC00, HYT00, HY010..HY096, 08S01) use ODBC 3.0 subclass origin.
        bool isOdbcSubclass =
            sqlState[2] is 'S' or 'T' or 'C' ||
            (cls.SequenceEqual("HY") && !sqlState.Equals("HY000", StringComparison.Ordinal));

        return ("ISO 9075", isOdbcSubclass ? "ODBC 3.0" : "ISO 9075");
    }
}

/// <summary>
/// Per-handle ODBC 3.8 diagnostic storage (II-14 §35; A-02 <c>R-ODBC-1</c> <c>ODBC-DIAG</c>, <c>T-PLAT-58</c>).
/// Enforces:
/// <list type="bullet">
/// <item>Every non-diagnostic ODBC function clears prior diagnostics on the target handle before running.</item>
/// <item><c>SQLGetDiagRecW</c> and <c>SQLGetDiagFieldW</c> are strictly nonposting and never clear or mutate records.</item>
/// <item>Multi-record ranking places errors before warnings, then ascending row number, then ascending column number, then posting order.</item>
/// </list>
/// </summary>
internal sealed class OdbcDiagnosticArea
{
    private readonly Lock _gate = new();
    private readonly List<OdbcDiagnosticRecord> _records = [];
    private long _nextSequence;
    private bool _sorted = true;
    private short _returnCode = SQL_SUCCESS;
    private nint _rowCount;
    private nint _cursorRowCount;
    private string _dynamicFunction = string.Empty;
    private int _dynamicFunctionCode = SQL_DIAG_UNKNOWN_STATEMENT;

    public short ReturnCode { get { lock (_gate) { return _returnCode; } } }
    public nint RowCount { get { lock (_gate) { return _rowCount; } } set { lock (_gate) { _rowCount = value; } } }
    public nint CursorRowCount { get { lock (_gate) { return _cursorRowCount; } } set { lock (_gate) { _cursorRowCount = value; } } }
    public string DynamicFunction { get { lock (_gate) { return _dynamicFunction; } } set { lock (_gate) { _dynamicFunction = value; } } }
    public int DynamicFunctionCode { get { lock (_gate) { return _dynamicFunctionCode; } } set { lock (_gate) { _dynamicFunctionCode = value; } } }

    public int Count { get { lock (_gate) { return _records.Count; } } }

    /// <summary>Clears all diagnostic records and resets the header for a new non-diagnostic ODBC call.</summary>
    public void Clear(short returnCode = SQL_SUCCESS)
    {
        lock (_gate)
        {
            _records.Clear();
            _sorted = true;
            _returnCode = returnCode;
            _rowCount = 0;
            _cursorRowCount = 0;
            _dynamicFunction = string.Empty;
            _dynamicFunctionCode = SQL_DIAG_UNKNOWN_STATEMENT;
        }
    }

    public void SetReturnCode(short returnCode)
    {
        lock (_gate)
        {
            _returnCode = returnCode;
        }
    }

    public void SetExecutionHeader(nint rowCount, string dynamicFunction, int dynamicFunctionCode)
    {
        lock (_gate)
        {
            _rowCount = rowCount;
            _dynamicFunction = dynamicFunction;
            _dynamicFunctionCode = dynamicFunctionCode;
        }
    }

    public void Post(OdbcDiagnosticRecord record, short returnCode)
    {
        lock (_gate)
        {
            _records.Add(record);
            _sorted = false;
            _returnCode = returnCode;
        }
    }

    public short PostError(
        string sqlState,
        int nativeError,
        string message,
        nint rowNumber = SQL_NO_ROW_NUMBER,
        int columnNumber = SQL_NO_COLUMN_NUMBER,
        string connectionName = "",
        string serverName = "")
    {
        lock (_gate)
        {
            _records.Add(OdbcDiagnosticRecord.Create(sqlState, nativeError, message, ++_nextSequence, rowNumber, columnNumber, connectionName, serverName));
            _sorted = false;
            _returnCode = SQL_ERROR;
        }
        return SQL_ERROR;
    }

    public short PostWarning(
        string sqlState,
        int nativeError,
        string message,
        nint rowNumber = SQL_NO_ROW_NUMBER,
        int columnNumber = SQL_NO_COLUMN_NUMBER,
        string connectionName = "",
        string serverName = "")
    {
        lock (_gate)
        {
            short nextReturn = _returnCode == SQL_ERROR ? SQL_ERROR : SQL_SUCCESS_WITH_INFO;
            _records.Add(OdbcDiagnosticRecord.Create(sqlState, nativeError, message, ++_nextSequence, rowNumber, columnNumber, connectionName, serverName));
            _sorted = false;
            _returnCode = nextReturn;
            return nextReturn;
        }
    }

    public OdbcDiagnosticRecord? GetRankedRecord(int oneBasedRecNumber)
    {
        lock (_gate)
        {
            if (oneBasedRecNumber <= 0 || oneBasedRecNumber > _records.Count)
            {
                return null;
            }
            EnsureSortedLocked();
            return _records[oneBasedRecNumber - 1];
        }
    }

    /// <summary>
    /// Nonposting <c>SQLGetDiagRecW</c> implementation. Buffer lengths and <paramref name="textLengthPtr"/> are in
    /// <b>characters</b> (<c>SQLWCHAR</c>) per Windows SDK <c>sqlucode.h</c> lines 210–220.
    /// Never clears or posts diagnostic records.
    /// </summary>
    public unsafe short GetDiagRecW(
        short recNumber,
        ushort* sqlState,
        int* nativeErrorPtr,
        ushort* messageText,
        short bufferLengthChars,
        short* textLengthPtr)
    {
        if (recNumber <= 0 || bufferLengthChars < 0)
        {
            return SQL_ERROR;
        }

        OdbcDiagnosticRecord? rec = GetRankedRecord(recNumber);
        if (rec is null)
        {
            return SQL_NO_DATA;
        }

        WriteSqlState(rec.SqlState, sqlState);
        if (nativeErrorPtr is not null)
        {
            *nativeErrorPtr = rec.NativeError;
        }

        bool truncated = WriteUnicodeChars(rec.MessageText, messageText, bufferLengthChars, textLengthPtr);
        return truncated ? SQL_SUCCESS_WITH_INFO : SQL_SUCCESS;
    }

    /// <summary>
    /// Nonposting <c>SQLGetDiagFieldW</c> implementation. String field buffer lengths and <paramref name="stringLengthPtr"/>
    /// are in <b>bytes</b> per Windows SDK <c>sqlucode.h</c> lines 197–208 and ODBC 3.8.
    /// Never clears or posts diagnostic records.
    /// </summary>
    public unsafe short GetDiagFieldW(
        short handleType,
        short recNumber,
        short diagIdentifier,
        void* diagInfoPtr,
        short bufferLengthBytes,
        short* stringLengthPtr)
    {
        // Header fields ignore RecNumber.
        switch (diagIdentifier)
        {
            case SQL_DIAG_RETURNCODE:
                if (diagInfoPtr is not null)
                {
                    *(short*)diagInfoPtr = ReturnCode;
                }
                if (stringLengthPtr is not null)
                {
                    *stringLengthPtr = sizeof(short);
                }
                return SQL_SUCCESS;

            case SQL_DIAG_NUMBER:
                if (diagInfoPtr is not null)
                {
                    *(int*)diagInfoPtr = Count;
                }
                if (stringLengthPtr is not null)
                {
                    *stringLengthPtr = sizeof(int);
                }
                return SQL_SUCCESS;

            case SQL_DIAG_ROW_COUNT:
                if (handleType != SQL_HANDLE_STMT)
                {
                    return SQL_ERROR;
                }
                if (diagInfoPtr is not null)
                {
                    *(nint*)diagInfoPtr = RowCount;
                }
                if (stringLengthPtr is not null)
                {
                    *stringLengthPtr = (short)sizeof(nint);
                }
                return SQL_SUCCESS;

            case SQL_DIAG_CURSOR_ROW_COUNT:
                if (handleType != SQL_HANDLE_STMT)
                {
                    return SQL_ERROR;
                }
                if (diagInfoPtr is not null)
                {
                    *(nint*)diagInfoPtr = CursorRowCount;
                }
                if (stringLengthPtr is not null)
                {
                    *stringLengthPtr = (short)sizeof(nint);
                }
                return SQL_SUCCESS;

            case SQL_DIAG_DYNAMIC_FUNCTION:
                if (handleType != SQL_HANDLE_STMT || bufferLengthBytes < 0)
                {
                    return SQL_ERROR;
                }
                return WriteUnicodeBytesSmallInt(DynamicFunction, diagInfoPtr, bufferLengthBytes, stringLengthPtr)
                    ? SQL_SUCCESS_WITH_INFO
                    : SQL_SUCCESS;

            case SQL_DIAG_DYNAMIC_FUNCTION_CODE:
                if (handleType != SQL_HANDLE_STMT)
                {
                    return SQL_ERROR;
                }
                if (diagInfoPtr is not null)
                {
                    *(int*)diagInfoPtr = DynamicFunctionCode;
                }
                if (stringLengthPtr is not null)
                {
                    *stringLengthPtr = sizeof(int);
                }
                return SQL_SUCCESS;
        }

        // Record fields require 1 <= recNumber <= Count; validate DiagIdentifier, handle type, and
        // non-negative string buffer length BEFORE returning SQL_NO_DATA so invalid arguments never mask as SQL_NO_DATA.
        if (recNumber <= 0)
        {
            return SQL_ERROR;
        }

        switch (diagIdentifier)
        {
            case SQL_DIAG_SQLSTATE:
            case SQL_DIAG_MESSAGE_TEXT:
            case SQL_DIAG_CLASS_ORIGIN:
            case SQL_DIAG_SUBCLASS_ORIGIN:
            case SQL_DIAG_CONNECTION_NAME:
            case SQL_DIAG_SERVER_NAME:
                if (bufferLengthBytes < 0)
                {
                    return SQL_ERROR;
                }
                break;

            case SQL_DIAG_NATIVE:
                break;

            case SQL_DIAG_ROW_NUMBER:
            case SQL_DIAG_COLUMN_NUMBER:
                if (handleType != SQL_HANDLE_STMT)
                {
                    return SQL_ERROR;
                }
                break;

            default:
                return SQL_ERROR;
        }

        OdbcDiagnosticRecord? rec = GetRankedRecord(recNumber);
        if (rec is null)
        {
            return SQL_NO_DATA;
        }

        switch (diagIdentifier)
        {
            case SQL_DIAG_SQLSTATE:
                return WriteUnicodeBytesSmallInt(rec.SqlState, diagInfoPtr, bufferLengthBytes, stringLengthPtr)
                    ? SQL_SUCCESS_WITH_INFO
                    : SQL_SUCCESS;

            case SQL_DIAG_NATIVE:
                if (diagInfoPtr is not null)
                {
                    *(int*)diagInfoPtr = rec.NativeError;
                }
                if (stringLengthPtr is not null)
                {
                    *stringLengthPtr = sizeof(int);
                }
                return SQL_SUCCESS;

            case SQL_DIAG_MESSAGE_TEXT:
                return WriteUnicodeBytesSmallInt(rec.MessageText, diagInfoPtr, bufferLengthBytes, stringLengthPtr)
                    ? SQL_SUCCESS_WITH_INFO
                    : SQL_SUCCESS;

            case SQL_DIAG_CLASS_ORIGIN:
                return WriteUnicodeBytesSmallInt(rec.ClassOrigin, diagInfoPtr, bufferLengthBytes, stringLengthPtr)
                    ? SQL_SUCCESS_WITH_INFO
                    : SQL_SUCCESS;

            case SQL_DIAG_SUBCLASS_ORIGIN:
                return WriteUnicodeBytesSmallInt(rec.SubclassOrigin, diagInfoPtr, bufferLengthBytes, stringLengthPtr)
                    ? SQL_SUCCESS_WITH_INFO
                    : SQL_SUCCESS;

            case SQL_DIAG_CONNECTION_NAME:
                return WriteUnicodeBytesSmallInt(rec.ConnectionName, diagInfoPtr, bufferLengthBytes, stringLengthPtr)
                    ? SQL_SUCCESS_WITH_INFO
                    : SQL_SUCCESS;

            case SQL_DIAG_SERVER_NAME:
                return WriteUnicodeBytesSmallInt(rec.ServerName, diagInfoPtr, bufferLengthBytes, stringLengthPtr)
                    ? SQL_SUCCESS_WITH_INFO
                    : SQL_SUCCESS;

            case SQL_DIAG_ROW_NUMBER:
                if (diagInfoPtr is not null)
                {
                    *(nint*)diagInfoPtr = rec.RowNumber;
                }
                if (stringLengthPtr is not null)
                {
                    *stringLengthPtr = (short)sizeof(nint);
                }
                return SQL_SUCCESS;

            case SQL_DIAG_COLUMN_NUMBER:
                if (diagInfoPtr is not null)
                {
                    *(int*)diagInfoPtr = rec.ColumnNumber;
                }
                if (stringLengthPtr is not null)
                {
                    *stringLengthPtr = sizeof(int);
                }
                return SQL_SUCCESS;

            default:
                return SQL_ERROR;
        }
    }

    private void EnsureSortedLocked()
    {
        if (_sorted)
        {
            return;
        }
        _records.Sort(CompareRecords);
        _sorted = true;
    }

    private static int CompareRecords(OdbcDiagnosticRecord a, OdbcDiagnosticRecord b)
    {
        // 1. Errors before warnings (SQLSTATE class != "01" before "01").
        int severity = a.IsWarning.CompareTo(b.IsWarning);
        if (severity != 0)
        {
            return severity;
        }

        // 2. Row order: positive 1-based rows ascending, then SQL_ROW_NUMBER_UNKNOWN (-2), then SQL_NO_ROW_NUMBER (-1).
        int rowRank = RowRank(a.RowNumber).CompareTo(RowRank(b.RowNumber));
        if (rowRank != 0)
        {
            return rowRank;
        }
        if (a.RowNumber >= 1 && b.RowNumber >= 1)
        {
            int rowCompare = a.RowNumber.CompareTo(b.RowNumber);
            if (rowCompare != 0)
            {
                return rowCompare;
            }
        }

        // 3. Column order: positive 1-based columns ascending, then unknown, then none.
        int colRank = ColumnRank(a.ColumnNumber).CompareTo(ColumnRank(b.ColumnNumber));
        if (colRank != 0)
        {
            return colRank;
        }
        if (a.ColumnNumber >= 1 && b.ColumnNumber >= 1)
        {
            int colCompare = a.ColumnNumber.CompareTo(b.ColumnNumber);
            if (colCompare != 0)
            {
                return colCompare;
            }
        }

        // 4. Stable insertion order.
        return a.Sequence.CompareTo(b.Sequence);
    }

    private static int RowRank(nint rowNumber) => rowNumber switch
    {
        >= 1 => 0,
        SQL_ROW_NUMBER_UNKNOWN => 1,
        _ => 2,
    };

    private static int ColumnRank(int colNumber) => colNumber switch
    {
        >= 1 => 0,
        SQL_COLUMN_NUMBER_UNKNOWN => 1,
        _ => 2,
    };
}
