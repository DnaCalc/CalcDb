using static CalcDb.Com.Odbc.OdbcAbiConstants;

namespace CalcDb.Com.Odbc;

/// <summary>
/// Core Windows x64 ODBC 3.8 driver entry-point implementations for <c>W-L6/manager-handles-descriptors</c>
/// (<c>qpjx</c>; II-14 §§31–35; A-02 <c>R-ODBC-1</c>: <c>ODBC-LOAD</c>, <c>ODBC-ABI</c>, <c>ODBC-STATE</c>,
/// <c>ODBC-DESC</c>, <c>ODBC-DIAG</c>, <c>ODBC-CLIENT</c>; <c>T-PLAT-58/59</c>, <c>T-INT-02/03</c>).
/// Completely independent of <c>CalcDb.Com.OleDb</c>, <c>CalcDb.Com.Dao</c>, and <c>CalcDb.Com.Ado</c>.
/// </summary>
internal static unsafe class OdbcDriver
{
    public static OdbcHandleTable Handles => OdbcHandleTable.Default;

    public static short AllocHandle(short handleType, nint inputHandle, nint* outputHandlePtr)
    {
        if (outputHandlePtr is null)
        {
            if (handleType != SQL_HANDLE_ENV && TryResolveParentForAlloc(handleType, inputHandle, out OdbcHandle? parent))
            {
                parent!.Diagnostics.Clear();
                return parent.Diagnostics.PostError("HY009", 0, "Invalid use of null OutputHandlePtr.");
            }
            return handleType == SQL_HANDLE_ENV ? SQL_ERROR : SQL_INVALID_HANDLE;
        }

        *outputHandlePtr = SQL_NULL_HANDLE;

        switch (handleType)
        {
            case SQL_HANDLE_ENV:
                {
                    if (inputHandle != SQL_NULL_HANDLE)
                    {
                        return SQL_INVALID_HANDLE;
                    }
                    OdbcEnvironmentHandle env = new(Handles.AllocateValue(SQL_HANDLE_ENV));
                    Handles.Register(env);
                    *outputHandlePtr = env.HandleValue;
                    return SQL_SUCCESS;
                }

            case SQL_HANDLE_DBC:
                {
                    if (!Handles.TryGet(SQL_HANDLE_ENV, inputHandle, out OdbcEnvironmentHandle? env) || env is null)
                    {
                        return SQL_INVALID_HANDLE;
                    }
                    env.Diagnostics.Clear();
                    env.LastRefusalReason = null;

                    if (env.OdbcVersion is null)
                    {
                        return env.Diagnostics.PostError(
                            "HY010",
                            0,
                            "Function sequence error: SQL_ATTR_ODBC_VERSION must be set before allocating a connection handle.");
                    }

                    OdbcConnectionHandle dbc = new(Handles.AllocateValue(SQL_HANDLE_DBC), env);
                    Handles.Register(dbc);
                    env.RegisterConnection(dbc);
                    *outputHandlePtr = dbc.HandleValue;
                    return SQL_SUCCESS;
                }

            case SQL_HANDLE_STMT:
                {
                    if (!Handles.TryGet(SQL_HANDLE_DBC, inputHandle, out OdbcConnectionHandle? dbc) || dbc is null)
                    {
                        return SQL_INVALID_HANDLE;
                    }
                    dbc.Diagnostics.Clear();
                    dbc.LastRefusalReason = null;

                    if (dbc.State == OdbcConnectionState.Allocated)
                    {
                        return dbc.Diagnostics.PostError("08003", 0, "Connection not open.");
                    }
                    if (dbc.State == OdbcConnectionState.Unresolved)
                    {
                        return dbc.Diagnostics.PostError("HY010", 0, "Function sequence error: connection is in an unresolved state.");
                    }

                    OdbcStatementHandle stmt = new(Handles.AllocateValue(SQL_HANDLE_STMT), dbc, Handles);
                    Handles.Register(stmt);
                    dbc.RegisterStatement(stmt);
                    *outputHandlePtr = stmt.HandleValue;
                    return SQL_SUCCESS;
                }

            case SQL_HANDLE_DESC:
                {
                    if (!Handles.TryGet(SQL_HANDLE_DBC, inputHandle, out OdbcConnectionHandle? dbc) || dbc is null)
                    {
                        return SQL_INVALID_HANDLE;
                    }
                    dbc.Diagnostics.Clear();
                    dbc.LastRefusalReason = null;

                    if (dbc.State == OdbcConnectionState.Allocated)
                    {
                        return dbc.Diagnostics.PostError("08003", 0, "Connection not open.");
                    }
                    if (dbc.State == OdbcConnectionState.Unresolved)
                    {
                        return dbc.Diagnostics.PostError("HY010", 0, "Function sequence error: connection is in an unresolved state.");
                    }

                    OdbcDescriptorHandle desc = new(
                        Handles.AllocateValue(SQL_HANDLE_DESC),
                        dbc,
                        ownerStatement: null,
                        OdbcDescriptorKind.ExplicitApp);
                    Handles.Register(desc);
                    dbc.RegisterExplicitDescriptor(desc);
                    *outputHandlePtr = desc.HandleValue;
                    return SQL_SUCCESS;
                }

            default:
                return SQL_INVALID_HANDLE;
        }
    }

    public static short FreeHandle(short handleType, nint handle)
    {
        switch (handleType)
        {
            case SQL_HANDLE_ENV:
                {
                    if (!Handles.TryGet(SQL_HANDLE_ENV, handle, out OdbcEnvironmentHandle? env) || env is null)
                    {
                        return SQL_INVALID_HANDLE;
                    }
                    env.Diagnostics.Clear();
                    if (env.HasLiveConnections)
                    {
                        return env.Diagnostics.PostError(
                            "HY010",
                            0,
                            "Function sequence error: environment still has allocated connection handles.");
                    }
                    Handles.Unregister(env);
                    return SQL_SUCCESS;
                }

            case SQL_HANDLE_DBC:
                {
                    if (!Handles.TryGet(SQL_HANDLE_DBC, handle, out OdbcConnectionHandle? dbc) || dbc is null)
                    {
                        return SQL_INVALID_HANDLE;
                    }
                    dbc.Diagnostics.Clear();
                    if (dbc.State != OdbcConnectionState.Allocated)
                    {
                        return dbc.Diagnostics.PostError(
                            "HY010",
                            0,
                            "Function sequence error: connection is still open; call SQLDisconnect before SQLFreeHandle.");
                    }
                    if (dbc.HasLiveChildren)
                    {
                        return dbc.Diagnostics.PostError(
                            "HY010",
                            0,
                            "Function sequence error: connection still has allocated child handles.");
                    }
                    dbc.ParentEnvironment.UnregisterConnection(dbc);
                    Handles.Unregister(dbc);
                    return SQL_SUCCESS;
                }

            case SQL_HANDLE_STMT:
                {
                    if (!Handles.TryGet(SQL_HANDLE_STMT, handle, out OdbcStatementHandle? stmt) || stmt is null)
                    {
                        return SQL_INVALID_HANDLE;
                    }
                    stmt.Diagnostics.Clear();
                    if (stmt.State == OdbcStatementState.SuspendedUnresolved || stmt.HasActiveOperation)
                    {
                        return stmt.Diagnostics.PostError(
                            "HY010",
                            0,
                            "Function sequence error: statement has an active or unresolved operation.");
                    }
                    stmt.ParentConnection.UnregisterStatement(stmt);
                    stmt.FreeOwnedResources(Handles);
                    return SQL_SUCCESS;
                }

            case SQL_HANDLE_DESC:
                {
                    if (!Handles.TryGet(SQL_HANDLE_DESC, handle, out OdbcDescriptorHandle? desc) || desc is null)
                    {
                        return SQL_INVALID_HANDLE;
                    }
                    desc.Diagnostics.Clear();
                    if (desc.IsAutomatic)
                    {
                        return desc.Diagnostics.PostError(
                            "HY017",
                            0,
                            "Invalid use of an automatically allocated descriptor handle.");
                    }
                    desc.RevertAllAssociatedStatements();
                    desc.ParentConnection.UnregisterExplicitDescriptor(desc);
                    Handles.Unregister(desc);
                    return SQL_SUCCESS;
                }

            default:
                return SQL_INVALID_HANDLE;
        }
    }

    public static short DriverConnectW(
        nint hDbc,
        nint hwnd,
        ushort* inConnectionString,
        short stringLength1Chars,
        ushort* outConnectionString,
        short bufferLengthChars,
        short* stringLength2PtrChars,
        ushort driverCompletion)
    {
        if (!Handles.TryGet(SQL_HANDLE_DBC, hDbc, out OdbcConnectionHandle? dbc) || dbc is null)
        {
            return SQL_INVALID_HANDLE;
        }

        dbc.Diagnostics.Clear();
        dbc.LastRefusalReason = null;

        if (dbc.State != OdbcConnectionState.Allocated)
        {
            return dbc.Diagnostics.PostError("08002", 0, "Connection name in use.");
        }

        if (driverCompletion is not (SQL_DRIVER_NOPROMPT or SQL_DRIVER_COMPLETE or SQL_DRIVER_PROMPT or SQL_DRIVER_COMPLETE_REQUIRED))
        {
            return dbc.Diagnostics.PostError("HY110", 0, $"Invalid driver completion option {driverCompletion}.");
        }

        if (bufferLengthChars < 0)
        {
            return dbc.Diagnostics.PostError("HY090", 0, $"Invalid OutConnectionString buffer length {bufferLengthChars}.");
        }

        if (!TryReadUnicodeChars(inConnectionString, stringLength1Chars, out string rawConnStr))
        {
            return dbc.Diagnostics.PostError("HY090", 0, $"Invalid InConnectionString length {stringLength1Chars}.");
        }

        if (driverCompletion == SQL_DRIVER_PROMPT)
        {
            dbc.LastRefusalReason = "NotModelled.OdbcInteractivePrompt";
            return dbc.Diagnostics.PostError("HY000", 0, "Interactive ODBC prompt dialogs are not supported.");
        }

        if (!OdbcConnectionString.TryParse(rawConnStr, out OdbcConnectionString? parsed, out string? parseError) || parsed is null)
        {
            return dbc.Diagnostics.PostError("08001", 0, parseError ?? "Malformed ODBC connection string.");
        }

        if (parsed.Driver.Length > 0 && !IsAdmittedDriverName(parsed.Driver))
        {
            // r-oledb-odbc/odbc-path-free-connections: unrecognized driver name fails IM002.
            dbc.LastRefusalReason = $"NotModelled.OdbcExternalDriver({parsed.Driver})";
            return dbc.Diagnostics.PostError(
                "IM002",
                0,
                $"Data source name not found and no default driver specified (unrecognized driver '{parsed.Driver}').");
        }

        if (parsed.Dbq.Length == 0)
        {
            if (parsed.Dsn.Length > 0)
            {
                dbc.LastRefusalReason = "NotModelled.OdbcDsnLookup";
                return dbc.Diagnostics.PostError(
                    "IM002",
                    0,
                    $"Data source name '{parsed.Dsn}' not found and no default driver specified.");
            }
            if (driverCompletion is SQL_DRIVER_COMPLETE or SQL_DRIVER_COMPLETE_REQUIRED)
            {
                dbc.LastRefusalReason = "NotModelled.OdbcInteractivePrompt";
                return dbc.Diagnostics.PostError(
                    "08001",
                    0,
                    "Required connection attribute DBQ not specified and interactive dialogs are not supported.");
            }
            return dbc.Diagnostics.PostError(
                "08001",
                0,
                "Required connection attribute DBQ not specified and dialog prohibited (SQL_DRIVER_NOPROMPT).");
        }

        if (!IsAdmittedUserId(parsed.Uid))
        {
            dbc.LastRefusalReason = "NotModelled.OdbcWorkgroupSecurity";
            return dbc.Diagnostics.PostError(
                "28000",
                -1905,
                $"MDB user-level workgroup security for user '{parsed.Uid}' is not supported.");
        }

        bool effectiveReadOnly = parsed.ReadOnly ?? (dbc.AccessMode == SQL_MODE_READ_ONLY);

        if (!OdbcOpenDatabase.TryOpen(
                parsed.Dbq,
                parsed.Password,
                effectiveReadOnly,
                dbc.IsTableInUseByCursor,
                out OdbcOpenDatabase? database,
                out string sqlState,
                out int nativeError,
                out string openMessage,
                out string? refusalReason) || database is null)
        {
            dbc.LastRefusalReason = refusalReason;
            return dbc.Diagnostics.PostError(sqlState, nativeError, openMessage);
        }

        dbc.Database = database;
        dbc.ActiveConnectionString = parsed;
        dbc.State = OdbcConnectionState.Connected;

        string completed = parsed.FormatCompleted(database.FullPath, effectiveReadOnly);
        bool truncated = WriteUnicodeChars(completed, outConnectionString, bufferLengthChars, stringLength2PtrChars);
        if (truncated)
        {
            return dbc.Diagnostics.PostWarning("01004", 0, "String data, right truncated.");
        }

        return SQL_SUCCESS;
    }

    public static short ConnectW(
        nint hDbc,
        ushort* serverName,
        short nameLength1Chars,
        ushort* userName,
        short nameLength2Chars,
        ushort* authentication,
        short nameLength3Chars)
    {
        if (!Handles.TryGet(SQL_HANDLE_DBC, hDbc, out OdbcConnectionHandle? dbc) || dbc is null)
        {
            return SQL_INVALID_HANDLE;
        }

        dbc.Diagnostics.Clear();
        dbc.LastRefusalReason = null;

        if (dbc.State != OdbcConnectionState.Allocated)
        {
            return dbc.Diagnostics.PostError("08002", 0, "Connection name in use.");
        }

        if (!TryReadUnicodeChars(serverName, nameLength1Chars, out string dsnOrPath) ||
            !TryReadUnicodeChars(userName, nameLength2Chars, out string uid) ||
            !TryReadUnicodeChars(authentication, nameLength3Chars, out string pwd))
        {
            return dbc.Diagnostics.PostError("HY090", 0, "Invalid string or buffer length in SQLConnectW.");
        }

        if (!IsAdmittedUserId(uid))
        {
            dbc.LastRefusalReason = "NotModelled.OdbcWorkgroupSecurity";
            return dbc.Diagnostics.PostError(
                "28000",
                -1905,
                $"MDB user-level workgroup security for user '{uid}' is not supported.");
        }

        if (string.IsNullOrWhiteSpace(dsnOrPath))
        {
            return dbc.Diagnostics.PostError("IM002", 0, "Data source name not found and no default driver specified.");
        }

        // Direct file paths are opened directly; named registry DSNs are refused cleanly (never reads HKLM/ODBC.INI).
        if (!LooksLikeDatabaseFilePath(dsnOrPath))
        {
            dbc.LastRefusalReason = "NotModelled.OdbcDsnLookup";
            return dbc.Diagnostics.PostError(
                "IM002",
                0,
                $"Data source name '{dsnOrPath}' not found and no default driver specified.");
        }

        bool effectiveReadOnly = dbc.AccessMode == SQL_MODE_READ_ONLY;
        if (!OdbcOpenDatabase.TryOpen(
                dsnOrPath,
                pwd,
                effectiveReadOnly,
                dbc.IsTableInUseByCursor,
                out OdbcOpenDatabase? database,
                out string sqlState,
                out int nativeError,
                out string openMessage,
                out string? refusalReason) || database is null)
        {
            dbc.LastRefusalReason = refusalReason;
            return dbc.Diagnostics.PostError(sqlState, nativeError, openMessage);
        }

        dbc.Database = database;
        dbc.ActiveConnectionString = OdbcConnectionString.FromDirectConnect(database.FullPath, uid);
        dbc.State = OdbcConnectionState.Connected;
        return SQL_SUCCESS;
    }

    public static short Disconnect(nint hDbc)
    {
        if (!Handles.TryGet(SQL_HANDLE_DBC, hDbc, out OdbcConnectionHandle? dbc) || dbc is null)
        {
            return SQL_INVALID_HANDLE;
        }

        dbc.Diagnostics.Clear();
        dbc.LastRefusalReason = null;

        if (dbc.State == OdbcConnectionState.Allocated)
        {
            return dbc.Diagnostics.PostError("08003", 0, "Connection not open.");
        }
        if (dbc.State == OdbcConnectionState.InManualTransaction)
        {
            return dbc.Diagnostics.PostError("25000", 0, "Invalid transaction state: commit or roll back active transaction before SQLDisconnect.");
        }
        if (dbc.State == OdbcConnectionState.Unresolved)
        {
            return dbc.Diagnostics.PostError("HY010", 0, "Function sequence error: connection is in an unresolved state.");
        }
        if (dbc.HasUnresolvedStatements)
        {
            return dbc.Diagnostics.PostError("HY010", 0, "Function sequence error: connection has an unresolved statement operation.");
        }

        dbc.CloseAllChildrenOnDisconnect(Handles);
        dbc.CloseDatabase();
        return SQL_SUCCESS;
    }

    public static short FreeStmt(nint hStmt, ushort option)
    {
        if (option == SQL_DROP)
        {
            return FreeHandle(SQL_HANDLE_STMT, hStmt);
        }

        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }

        if (stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active operation.");
        }

        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        switch (option)
        {
            case SQL_CLOSE:
                return stmt.CloseCursor(requireOpenCursor: false);

            case SQL_UNBIND:
                if (stmt.State is OdbcStatementState.NeedData or OdbcStatementState.SuspendedUnresolved || stmt.HasActiveOperation)
                {
                    return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: cannot unbind while statement operation is active.");
                }
                stmt.ActiveArd.SetCountInternal(0);
                return SQL_SUCCESS;

            case SQL_RESET_PARAMS:
                if (stmt.State is OdbcStatementState.NeedData or OdbcStatementState.SuspendedUnresolved || stmt.HasActiveOperation)
                {
                    return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: cannot reset parameters while statement operation is active.");
                }
                stmt.ActiveApd.SetCountInternal(0);
                return SQL_SUCCESS;

            default:
                return stmt.Diagnostics.PostError("HY092", 0, $"Invalid SQLFreeStmt option {option}.");
        }
    }

    public static short CloseCursor(nint hStmt)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }

        if (stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active operation.");
        }

        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;
        return stmt.CloseCursor(requireOpenCursor: true);
    }

    /// <summary>
    /// Nonposting <c>SQLGetDiagRecW</c> (<c>ODBC-DIAG</c>; II-14 §35). Never clears or posts diagnostics.
    /// </summary>
    public static short GetDiagRecW(
        short handleType,
        nint handle,
        short recNumber,
        ushort* sqlState,
        int* nativeErrorPtr,
        ushort* messageText,
        short bufferLengthChars,
        short* textLengthPtr)
    {
        if (!Handles.TryGet(handleType, handle, out OdbcHandle? target) || target is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return target.Diagnostics.GetDiagRecW(
            recNumber,
            sqlState,
            nativeErrorPtr,
            messageText,
            bufferLengthChars,
            textLengthPtr);
    }

    /// <summary>
    /// Nonposting <c>SQLGetDiagFieldW</c> (<c>ODBC-DIAG</c>; II-14 §35). Never clears or posts diagnostics.
    /// </summary>
    public static short GetDiagFieldW(
        short handleType,
        nint handle,
        short recNumber,
        short diagIdentifier,
        void* diagInfoPtr,
        short bufferLengthBytes,
        short* stringLengthPtr)
    {
        if (!Handles.TryGet(handleType, handle, out OdbcHandle? target) || target is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return target.Diagnostics.GetDiagFieldW(
            handleType,
            recNumber,
            diagIdentifier,
            diagInfoPtr,
            bufferLengthBytes,
            stringLengthPtr);
    }

    public static short GetInfoW(
        nint hDbc,
        ushort infoType,
        void* infoValuePtr,
        short bufferLengthBytes,
        short* stringLengthPtr)
    {
        if (!Handles.TryGet(SQL_HANDLE_DBC, hDbc, out OdbcConnectionHandle? dbc) || dbc is null)
        {
            return SQL_INVALID_HANDLE;
        }

        dbc.Diagnostics.Clear();
        dbc.LastRefusalReason = null;

        if (dbc.State == OdbcConnectionState.Allocated || dbc.Database is null)
        {
            return dbc.Diagnostics.PostError("08003", 0, "Connection not open.");
        }
        if (bufferLengthBytes < 0)
        {
            return dbc.Diagnostics.PostError("HY090", 0, $"Invalid SQLGetInfoW BufferLength {bufferLengthBytes}.");
        }

        switch (infoType)
        {
            // String metadata (byte lengths per sqlucode.h lines 262-268).
            case SQL_DRIVER_NAME:
                return WriteInfoString(dbc, dbc.Identity.DriverName, infoValuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_DRIVER_VER:
                return WriteInfoString(dbc, dbc.Identity.DriverVersion, infoValuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_DRIVER_ODBC_VER:
                return WriteInfoString(dbc, dbc.Identity.DriverOdbcVersion, infoValuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_DBMS_NAME:
                return WriteInfoString(dbc, dbc.Identity.DbmsName, infoValuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_DBMS_VER:
                return WriteInfoString(dbc, dbc.Identity.DbmsVersion, infoValuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_DATABASE_NAME:
                return WriteInfoString(dbc, dbc.Database.FullPath, infoValuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_DATA_SOURCE_NAME:
                return WriteInfoString(dbc, Path.GetFileName(dbc.Database.FullPath), infoValuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_SERVER_NAME:
                return WriteInfoString(dbc, string.Empty, infoValuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_USER_NAME:
                return WriteInfoString(dbc, dbc.EffectiveUserName, infoValuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_DATA_SOURCE_READ_ONLY:
                return WriteInfoString(dbc, dbc.Database.IsReadOnly ? "Y" : "N", infoValuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_IDENTIFIER_QUOTE_CHAR:
                return WriteInfoString(dbc, "`", infoValuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_SEARCH_PATTERN_ESCAPE:
                return WriteInfoString(dbc, "\\", infoValuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_CATALOG_NAME:
                return WriteInfoString(dbc, "Y", infoValuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_ACCESSIBLE_TABLES:
                return WriteInfoString(dbc, "Y", infoValuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_ACCESSIBLE_PROCEDURES:
                return WriteInfoString(dbc, "N", infoValuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_INTEGRITY:
                return WriteInfoString(dbc, "N", infoValuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_DESCRIBE_PARAMETER:
                return WriteInfoString(dbc, "Y", infoValuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_XOPEN_CLI_YEAR:
                return WriteInfoString(dbc, "1995", infoValuePtr, bufferLengthBytes, stringLengthPtr);

            // 16-bit SQLUSMALLINT metadata.
            case SQL_MAX_DRIVER_CONNECTIONS:
                return WriteInfoUShort(0, infoValuePtr, stringLengthPtr);
            case SQL_MAX_CONCURRENT_ACTIVITIES:
                return WriteInfoUShort(0, infoValuePtr, stringLengthPtr);
            case SQL_MAX_COLUMN_NAME_LEN:
                return WriteInfoUShort(64, infoValuePtr, stringLengthPtr);
            case SQL_MAX_TABLE_NAME_LEN:
                return WriteInfoUShort(64, infoValuePtr, stringLengthPtr);
            case SQL_MAX_IDENTIFIER_LEN:
                return WriteInfoUShort(64, infoValuePtr, stringLengthPtr);
            case SQL_MAX_CURSOR_NAME_LEN:
                return WriteInfoUShort(64, infoValuePtr, stringLengthPtr);
            case SQL_MAX_CATALOG_NAME_LEN:
                return WriteInfoUShort(255, infoValuePtr, stringLengthPtr);
            case SQL_MAX_SCHEMA_NAME_LEN:
                return WriteInfoUShort(0, infoValuePtr, stringLengthPtr);
            case SQL_IDENTIFIER_CASE:
                return WriteInfoUShort(SQL_IC_MIXED, infoValuePtr, stringLengthPtr);
            case SQL_CURSOR_COMMIT_BEHAVIOR:
                return WriteInfoUShort(SQL_CB_CLOSE, infoValuePtr, stringLengthPtr);
            case SQL_CURSOR_ROLLBACK_BEHAVIOR:
                return WriteInfoUShort(SQL_CB_CLOSE, infoValuePtr, stringLengthPtr);
            case SQL_TXN_CAPABLE:
                // Honest per II-14 §§31, 35 (W-L6/mutation-transaction-cancel p2bs): DML transactions supported via TransactionCoordinator.
                return WriteInfoUShort(SQL_TC_DML, infoValuePtr, stringLengthPtr);
            case SQL_NULL_COLLATION:
                return WriteInfoUShort(SQL_NC_LOW, infoValuePtr, stringLengthPtr);

            // 32-bit SQLUINTEGER metadata.
            case SQL_GETDATA_EXTENSIONS:
                // W-L6 / r-odbc-1-dm/odbc-fetch-array-getdata-needdata-accdb: SQL_GD_BLOCK supported via SQLSetPos(SQL_POSITION).
                return WriteInfoUInt(SQL_GD_ANY_COLUMN | SQL_GD_ANY_ORDER | SQL_GD_BLOCK | SQL_GD_BOUND, infoValuePtr, stringLengthPtr);
            case SQL_FETCH_DIRECTION:
                return WriteInfoUInt(
                    SQL_FD_FETCH_NEXT | SQL_FD_FETCH_FIRST | SQL_FD_FETCH_LAST |
                    SQL_FD_FETCH_PRIOR | SQL_FD_FETCH_ABSOLUTE | SQL_FD_FETCH_RELATIVE,
                    infoValuePtr,
                    stringLengthPtr);
            case SQL_SCROLL_CONCURRENCY:
                return WriteInfoUInt(SQL_SCCO_READ_ONLY, infoValuePtr, stringLengthPtr);
            case SQL_CURSOR_SENSITIVITY:
                return WriteInfoUInt(SQL_UNSPECIFIED, infoValuePtr, stringLengthPtr);
            case SQL_ASYNC_MODE:
                return WriteInfoUInt(SQL_AM_NONE, infoValuePtr, stringLengthPtr);
            case SQL_TXN_ISOLATION_OPTION:
                return WriteInfoUInt(SQL_TXN_READ_COMMITTED, infoValuePtr, stringLengthPtr);
            case SQL_DEFAULT_TXN_ISOLATION:
                return WriteInfoUInt(SQL_TXN_READ_COMMITTED, infoValuePtr, stringLengthPtr);

            default:
                dbc.LastRefusalReason = $"NotModelled.OdbcInfoType({infoType})";
                return dbc.Diagnostics.PostError("HY096", 0, $"Unsupported SQLGetInfoW InfoType {infoType}.");
        }
    }

    public static short GetFunctions(nint hDbc, ushort functionId, ushort* supportedPtr)
    {
        if (!Handles.TryGet(SQL_HANDLE_DBC, hDbc, out OdbcConnectionHandle? dbc) || dbc is null)
        {
            return SQL_INVALID_HANDLE;
        }

        dbc.Diagnostics.Clear();
        dbc.LastRefusalReason = null;
        if (supportedPtr is null)
        {
            return dbc.Diagnostics.PostError("HY009", 0, "Invalid use of null SupportedPtr.");
        }

        if (functionId == SQL_API_ALL_FUNCTIONS)
        {
            Span<ushort> arr = new(supportedPtr, SQL_API_ALL_FUNCTIONS_SIZE);
            arr.Clear();
            foreach (ushort id in SupportedFunctionIds)
            {
                if (id < SQL_API_ALL_FUNCTIONS_SIZE)
                {
                    arr[id] = (ushort)SQL_TRUE;
                }
            }
            return SQL_SUCCESS;
        }

        if (functionId == SQL_API_ODBC3_ALL_FUNCTIONS)
        {
            Span<ushort> bitmap = new(supportedPtr, SQL_API_ODBC3_ALL_FUNCTIONS_SIZE);
            bitmap.Clear();
            foreach (ushort id in SupportedFunctionIds)
            {
                int word = id >> 4;
                if ((uint)word < (uint)bitmap.Length)
                {
                    bitmap[word] |= (ushort)(1 << (id & 0xF));
                }
            }
            return SQL_SUCCESS;
        }

        *supportedPtr = IsSupportedFunction(functionId) ? (ushort)SQL_TRUE : (ushort)SQL_FALSE;
        return SQL_SUCCESS;
    }

    public static short GetEnvAttr(
        nint hEnv,
        int attribute,
        void* valuePtr,
        int bufferLength,
        int* stringLengthPtr)
    {
        if (!Handles.TryGet(SQL_HANDLE_ENV, hEnv, out OdbcEnvironmentHandle? env) || env is null)
        {
            return SQL_INVALID_HANDLE;
        }

        env.Diagnostics.Clear();
        env.LastRefusalReason = null;

        switch (attribute)
        {
            case SQL_ATTR_ODBC_VERSION:
                if (env.OdbcVersion is null)
                {
                    return env.Diagnostics.PostError("HY010", 0, "Function sequence error: SQL_ATTR_ODBC_VERSION has not been set.");
                }
                WriteUIntAttr(env.OdbcVersion.Value, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            case SQL_ATTR_CONNECTION_POOLING:
                WriteUIntAttr(env.ConnectionPooling, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            case SQL_ATTR_CP_MATCH:
                WriteUIntAttr(env.CpMatch, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            case SQL_ATTR_OUTPUT_NTS:
                WriteIntAttr(env.OutputNts, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            default:
                return env.Diagnostics.PostError("HY092", 0, $"Invalid environment attribute {attribute}.");
        }
    }

    public static short SetEnvAttr(
        nint hEnv,
        int attribute,
        void* valuePtr,
        int stringLength)
    {
        if (!Handles.TryGet(SQL_HANDLE_ENV, hEnv, out OdbcEnvironmentHandle? env) || env is null)
        {
            return SQL_INVALID_HANDLE;
        }

        env.Diagnostics.Clear();
        env.LastRefusalReason = null;

        switch (attribute)
        {
            case SQL_ATTR_ODBC_VERSION:
                if (env.HasLiveConnections)
                {
                    return env.Diagnostics.PostError(
                        "HY010",
                        0,
                        "Function sequence error: cannot change SQL_ATTR_ODBC_VERSION while connection handles are allocated.");
                }
                if (!TryReadUIntValue(valuePtr, out uint odbcVer))
                {
                    return env.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_ODBC_VERSION value {(nuint)valuePtr}.");
                }
                // W-L6 / r-odbc-1-dm/odbc-load-info-state-accdb-mdb: SQL_OV_ODBC2, SQL_OV_ODBC3, and SQL_OV_ODBC3_80 are all accepted.
                if (odbcVer is not (SQL_OV_ODBC2 or SQL_OV_ODBC3 or SQL_OV_ODBC3_80))
                {
                    return env.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_ODBC_VERSION value {odbcVer}.");
                }
                env.OdbcVersion = odbcVer;
                return SQL_SUCCESS;

            case SQL_ATTR_CONNECTION_POOLING:
                if (env.HasLiveConnections)
                {
                    return env.Diagnostics.PostError("HY010", 0, "Cannot change SQL_ATTR_CONNECTION_POOLING while connections exist.");
                }
                if (!TryReadUIntValue(valuePtr, out uint pooling) ||
                    pooling is not (SQL_CP_OFF or SQL_CP_ONE_PER_DRIVER or SQL_CP_ONE_PER_HENV or SQL_CP_DRIVER_AWARE))
                {
                    return env.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_CONNECTION_POOLING value {(nuint)valuePtr}.");
                }
                env.ConnectionPooling = pooling;
                return SQL_SUCCESS;

            case SQL_ATTR_CP_MATCH:
                if (!TryReadUIntValue(valuePtr, out uint cpMatch) ||
                    cpMatch is not (SQL_CP_STRICT_MATCH or SQL_CP_RELAXED_MATCH))
                {
                    return env.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_CP_MATCH value {(nuint)valuePtr}.");
                }
                env.CpMatch = cpMatch;
                return SQL_SUCCESS;

            case SQL_ATTR_OUTPUT_NTS:
                if (!TryReadUIntValue(valuePtr, out uint outputNts))
                {
                    return env.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_OUTPUT_NTS value {(nuint)valuePtr}.");
                }
                if (outputNts == (uint)SQL_TRUE)
                {
                    env.OutputNts = SQL_TRUE;
                    return SQL_SUCCESS;
                }
                if (outputNts == (uint)SQL_FALSE)
                {
                    env.LastRefusalReason = "NotModelled.OdbcNonNullTerminatedOutput";
                    return env.Diagnostics.PostError("HYC00", 0, "SQL_ATTR_OUTPUT_NTS = SQL_FALSE is not implemented.");
                }
                return env.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_OUTPUT_NTS value {outputNts}.");

            default:
                return env.Diagnostics.PostError("HY092", 0, $"Invalid environment attribute {attribute}.");
        }
    }

    public static short GetConnectAttrW(
        nint hDbc,
        int attribute,
        void* valuePtr,
        int bufferLengthBytes,
        int* stringLengthPtr)
    {
        if (!Handles.TryGet(SQL_HANDLE_DBC, hDbc, out OdbcConnectionHandle? dbc) || dbc is null)
        {
            return SQL_INVALID_HANDLE;
        }

        dbc.Diagnostics.Clear();
        dbc.LastRefusalReason = null;

        switch (attribute)
        {
            case SQL_ATTR_ACCESS_MODE:
                WriteUIntAttr(dbc.EffectiveAccessMode, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            case SQL_ATTR_AUTOCOMMIT:
                WriteUIntAttr(dbc.Autocommit, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            case SQL_ATTR_LOGIN_TIMEOUT:
                WriteUIntAttr(dbc.LoginTimeout, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            case SQL_ATTR_CONNECTION_TIMEOUT:
                WriteUIntAttr(dbc.ConnectionTimeout, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            case SQL_ATTR_TXN_ISOLATION:
                WriteUIntAttr(dbc.TxnIsolation, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            case SQL_ATTR_ODBC_CURSORS:
                WriteUIntAttr(dbc.OdbcCursors, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            case SQL_ATTR_METADATA_ID:
                // W-L6 / r-odbc-1-dm/odbc-abi-desc-and-stmt-attrs-accdb: ACEODBC does not implement SQL_ATTR_METADATA_ID (HYC00, native 106 on Get & Set).
                return dbc.Diagnostics.PostError("HYC00", 106, "Optional feature not implemented");

            case SQL_ATTR_AUTO_IPD:
                WriteUIntAttr(dbc.AutoIpd, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            case SQL_ATTR_ASYNC_DBC_FUNCTIONS_ENABLE:
                WriteUIntAttr(dbc.AsyncDbcEnable, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            case SQL_ATTR_CONNECTION_DEAD:
                WriteIntAttr(dbc.ConnectionDead, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            case SQL_ATTR_CURRENT_CATALOG:
                {
                    if (dbc.State == OdbcConnectionState.Allocated)
                    {
                        return dbc.Diagnostics.PostError("08003", 0, "Connection not open.");
                    }
                    if (bufferLengthBytes < 0)
                    {
                        return dbc.Diagnostics.PostError("HY090", 0, $"Invalid SQLGetConnectAttrW BufferLength {bufferLengthBytes}.");
                    }
                    bool truncated = WriteUnicodeBytes(dbc.CurrentCatalog, valuePtr, bufferLengthBytes, stringLengthPtr);
                    return truncated
                        ? dbc.Diagnostics.PostWarning("01004", 0, "String data, right truncated.")
                        : SQL_SUCCESS;
                }

            default:
                return dbc.Diagnostics.PostError("HY092", 0, $"Invalid connection attribute {attribute}.");
        }
    }

    public static short SetConnectAttrW(
        nint hDbc,
        int attribute,
        void* valuePtr,
        int stringLength)
    {
        if (!Handles.TryGet(SQL_HANDLE_DBC, hDbc, out OdbcConnectionHandle? dbc) || dbc is null)
        {
            return SQL_INVALID_HANDLE;
        }

        dbc.Diagnostics.Clear();
        dbc.LastRefusalReason = null;

        switch (attribute)
        {
            case SQL_ATTR_ACCESS_MODE:
                if (!TryReadUIntValue(valuePtr, out uint accessMode) ||
                    accessMode is not (SQL_MODE_READ_WRITE or SQL_MODE_READ_ONLY))
                {
                    return dbc.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_ACCESS_MODE value {(nuint)valuePtr}.");
                }
                if (dbc.State != OdbcConnectionState.Allocated)
                {
                    return dbc.Diagnostics.PostError("HY011", 0, "Attribute cannot be set now: connection is already open.");
                }
                dbc.AccessMode = accessMode;
                return SQL_SUCCESS;

            case SQL_ATTR_AUTOCOMMIT:
                if (!TryReadUIntValue(valuePtr, out uint autocommit) ||
                    autocommit is not (SQL_AUTOCOMMIT_OFF or SQL_AUTOCOMMIT_ON))
                {
                    return dbc.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_AUTOCOMMIT value {(nuint)valuePtr}.");
                }
                return OdbcTransactionManager.SwitchAutocommit(dbc, autocommit);

            case SQL_ATTR_LOGIN_TIMEOUT:
                if (!TryReadUIntValue(valuePtr, out uint loginTimeout))
                {
                    return dbc.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_LOGIN_TIMEOUT value {(nuint)valuePtr}.");
                }
                dbc.LoginTimeout = loginTimeout;
                return SQL_SUCCESS;

            case SQL_ATTR_CONNECTION_TIMEOUT:
                if (!TryReadUIntValue(valuePtr, out uint connTimeout))
                {
                    return dbc.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_CONNECTION_TIMEOUT value {(nuint)valuePtr}.");
                }
                dbc.ConnectionTimeout = connTimeout;
                return SQL_SUCCESS;

            case SQL_ATTR_TXN_ISOLATION:
                if (dbc.State == OdbcConnectionState.InManualTransaction)
                {
                    return dbc.Diagnostics.PostError("HY011", 0, "Attribute cannot be set now: cannot change SQL_ATTR_TXN_ISOLATION while a transaction is active.");
                }
                if (dbc.State == OdbcConnectionState.Unresolved)
                {
                    return dbc.Diagnostics.PostError("HY010", 0, "Function sequence error: connection is in an unresolved state.");
                }
                if (!TryReadUIntValue(valuePtr, out uint iso) ||
                    iso is not (SQL_TXN_READ_UNCOMMITTED or SQL_TXN_READ_COMMITTED or SQL_TXN_REPEATABLE_READ or SQL_TXN_SERIALIZABLE))
                {
                    return dbc.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_TXN_ISOLATION value {(nuint)valuePtr}.");
                }
                if (iso != SQL_TXN_READ_COMMITTED)
                {
                    // W-L6 / r-odbc-1-dm/odbc-load-info-state-accdb-mdb: ACEODBC accepts only SQL_TXN_READ_COMMITTED (2)
                    // and refuses READ_UNCOMMITTED (1), REPEATABLE_READ (4), and SERIALIZABLE (8) with HYC00 (native 106).
                    return dbc.Diagnostics.PostError("HYC00", 106, "Optional feature not implemented");
                }
                dbc.TxnIsolation = SQL_TXN_READ_COMMITTED;
                return SQL_SUCCESS;

            case SQL_ATTR_ODBC_CURSORS:
                if (dbc.State != OdbcConnectionState.Allocated)
                {
                    return dbc.Diagnostics.PostError("08002", 0, "SQL_ATTR_ODBC_CURSORS must be set before connecting.");
                }
                if (!TryReadUIntValue(valuePtr, out uint cursors) ||
                    cursors is not (SQL_CUR_USE_IF_NEEDED or SQL_CUR_USE_ODBC or SQL_CUR_USE_DRIVER))
                {
                    return dbc.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_ODBC_CURSORS value {(nuint)valuePtr}.");
                }
                dbc.OdbcCursors = cursors;
                return SQL_SUCCESS;

            case SQL_ATTR_METADATA_ID:
                if (!TryReadUIntValue(valuePtr, out uint metaId) ||
                    metaId is not ((uint)SQL_FALSE or (uint)SQL_TRUE))
                {
                    return dbc.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_METADATA_ID value {(nuint)valuePtr}.");
                }
                // W-L6 / r-odbc-1-dm/odbc-abi-desc-and-stmt-attrs-accdb: ACEODBC refuses SQL_ATTR_METADATA_ID (both SQL_FALSE and SQL_TRUE) with HYC00 (native 106).
                return dbc.Diagnostics.PostError("HYC00", 106, "Optional feature not implemented");

            case SQL_ATTR_ASYNC_DBC_FUNCTIONS_ENABLE:
                if (!TryReadUIntValue(valuePtr, out uint asyncDbc))
                {
                    return dbc.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_ASYNC_DBC_FUNCTIONS_ENABLE value {(nuint)valuePtr}.");
                }
                if (asyncDbc == SQL_ASYNC_DBC_ENABLE_OFF)
                {
                    dbc.AsyncDbcEnable = SQL_ASYNC_DBC_ENABLE_OFF;
                    return SQL_SUCCESS;
                }
                if (asyncDbc == SQL_ASYNC_DBC_ENABLE_ON)
                {
                    dbc.LastRefusalReason = "NotModelled.OdbcAsyncConnection";
                    return dbc.Diagnostics.PostError("HYC00", 0, "Asynchronous ODBC connection operations are not implemented.");
                }
                return dbc.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_ASYNC_DBC_FUNCTIONS_ENABLE value {asyncDbc}.");

            case SQL_ATTR_AUTO_IPD:
            case SQL_ATTR_CONNECTION_DEAD:
                return dbc.Diagnostics.PostError("HY092", 0, $"Connection attribute {attribute} is read-only.");

            case SQL_ATTR_ANSI_APP:
                // sqlext.h lines 136-138: a Unicode driver with identical behavior for ANSI/Unicode apps returns SQL_ERROR.
                return dbc.Diagnostics.PostError("HYC00", 0, "Unicode driver does not specialize ANSI application pooling.");

            case SQL_ATTR_CURRENT_CATALOG:
                if (dbc.State == OdbcConnectionState.Allocated)
                {
                    return dbc.Diagnostics.PostError("08003", 0, "Connection not open.");
                }
                dbc.LastRefusalReason = "NotModelled.OdbcSwitchCatalog";
                return dbc.Diagnostics.PostError("HYC00", 0, "Switching catalog on an open Access database connection is not supported.");

            default:
                return dbc.Diagnostics.PostError("HY092", 0, $"Invalid connection attribute {attribute}.");
        }
    }

    public static short GetStmtAttrW(
        nint hStmt,
        int attribute,
        void* valuePtr,
        int bufferLengthBytes,
        int* stringLengthPtr)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }

        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State is OdbcStatementState.NeedData or OdbcStatementState.SuspendedUnresolved || stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError(
                "HY010",
                0,
                "Function sequence error: cannot read statement attributes during an active or unresolved operation.");
        }

        switch (attribute)
        {
            // Four descriptor handle attributes (always 64-bit SQLHANDLE on x64).
            case SQL_ATTR_APP_ROW_DESC:
                WritePointerAttr(stmt.ActiveArd.HandleValue, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_APP_PARAM_DESC:
                WritePointerAttr(stmt.ActiveApd.HandleValue, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_IMP_ROW_DESC:
                WritePointerAttr(stmt.ImplicitIrd.HandleValue, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_IMP_PARAM_DESC:
                WritePointerAttr(stmt.ImplicitIpd.HandleValue, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            // ARD-mirrored attributes.
            case SQL_ATTR_ROW_ARRAY_SIZE:
                WriteULenAttr(stmt.ActiveArd.ArraySize, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_ROW_BIND_TYPE:
                WriteUIntAttr(stmt.ActiveArd.BindType, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_ROW_BIND_OFFSET_PTR:
                WritePointerAttr(stmt.ActiveArd.BindOffsetPtr, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_ROW_OPERATION_PTR:
                WritePointerAttr(stmt.ActiveArd.ArrayStatusPtr, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            // IRD-mirrored attributes.
            case SQL_ATTR_ROW_STATUS_PTR:
                WritePointerAttr(stmt.ImplicitIrd.ArrayStatusPtr, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_ROWS_FETCHED_PTR:
                WritePointerAttr(stmt.ImplicitIrd.RowsProcessedPtr, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            // APD-mirrored attributes.
            case SQL_ATTR_PARAMSET_SIZE:
                WriteULenAttr(stmt.ActiveApd.ArraySize, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_PARAM_BIND_TYPE:
                WriteUIntAttr(stmt.ActiveApd.BindType, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_PARAM_BIND_OFFSET_PTR:
                WritePointerAttr(stmt.ActiveApd.BindOffsetPtr, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_PARAM_OPERATION_PTR:
                WritePointerAttr(stmt.ActiveApd.ArrayStatusPtr, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            // IPD-mirrored attributes.
            case SQL_ATTR_PARAM_STATUS_PTR:
                WritePointerAttr(stmt.ImplicitIpd.ArrayStatusPtr, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_PARAMS_PROCESSED_PTR:
                WritePointerAttr(stmt.ImplicitIpd.RowsProcessedPtr, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            // Statement-owned attributes.
            case SQL_ATTR_CURSOR_TYPE:
                WriteUIntAttr(stmt.CursorType, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_CURSOR_SCROLLABLE:
                WriteUIntAttr(stmt.CursorScrollable, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_CURSOR_SENSITIVITY:
                WriteUIntAttr(stmt.CursorSensitivity, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_CONCURRENCY:
                WriteUIntAttr(stmt.Concurrency, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_MAX_ROWS:
                WriteULenAttr(stmt.MaxRows, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_MAX_LENGTH:
                WriteULenAttr(stmt.MaxLength, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_NOSCAN:
                WriteUIntAttr(stmt.Noscan, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_QUERY_TIMEOUT:
                WriteULenAttr(stmt.QueryTimeout, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_RETRIEVE_DATA:
                WriteUIntAttr(stmt.RetrieveData, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_USE_BOOKMARKS:
                WriteUIntAttr(stmt.UseBookmarks, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_ENABLE_AUTO_IPD:
                WriteUIntAttr(stmt.EnableAutoIpd, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_METADATA_ID:
                // W-L6 / r-odbc-1-dm/odbc-abi-desc-and-stmt-attrs-accdb: ACEODBC does not implement SQL_ATTR_METADATA_ID (HYC00, native 106 on Get & Set).
                return stmt.Diagnostics.PostError("HYC00", 106, "Optional feature not implemented");
            case SQL_ATTR_ASYNC_ENABLE:
                WriteUIntAttr(stmt.AsyncEnable, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_FETCH_BOOKMARK_PTR:
                WritePointerAttr(stmt.FetchBookmarkPtr, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_KEYSET_SIZE:
                WriteULenAttr(stmt.KeysetSize, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_SIMULATE_CURSOR:
                WriteUIntAttr(stmt.SimulateCursor, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_ATTR_ROW_NUMBER:
                if (stmt.State != OdbcStatementState.CursorOpen)
                {
                    return stmt.Diagnostics.PostError("24000", 0, "Invalid cursor state: no cursor is open.");
                }
                WriteULenAttr(stmt.CurrentRowNumber, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            default:
                return stmt.Diagnostics.PostError("HY092", 0, $"Invalid statement attribute {attribute}.");
        }
    }

    public static short SetStmtAttrW(
        nint hStmt,
        int attribute,
        void* valuePtr,
        int stringLength)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }

        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State is OdbcStatementState.NeedData or OdbcStatementState.SuspendedUnresolved || stmt.HasActiveOperation)
        {
            return stmt.Diagnostics.PostError(
                "HY010",
                0,
                "Function sequence error: cannot modify statement attributes during an active or unresolved operation.");
        }

        nint rawPtr = (nint)valuePtr;
        nuint rawULen = unchecked((nuint)rawPtr);

        switch (attribute)
        {
            case SQL_ATTR_IMP_ROW_DESC:
            case SQL_ATTR_IMP_PARAM_DESC:
                return stmt.Diagnostics.PostError(
                    "HY017",
                    0,
                    "Invalid use of an automatically allocated descriptor handle: implementation descriptors cannot be replaced.");

            case SQL_ATTR_APP_ROW_DESC:
                return AssociateApplicationDescriptor(stmt, isArd: true, rawPtr);

            case SQL_ATTR_APP_PARAM_DESC:
                return AssociateApplicationDescriptor(stmt, isArd: false, rawPtr);

            // ARD-mirrored attributes.
            case SQL_ATTR_ROW_ARRAY_SIZE:
                if (rawULen == 0)
                {
                    return stmt.Diagnostics.PostError("HY024", 0, "SQL_ATTR_ROW_ARRAY_SIZE must be >= 1.");
                }
                stmt.ActiveArd.ArraySize = rawULen;
                stmt.ActiveArd.BumpGeneration();
                return SQL_SUCCESS;

            case SQL_ATTR_ROW_BIND_TYPE:
                if (!TryReadUIntValue(valuePtr, out uint rowBindType))
                {
                    return stmt.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_ROW_BIND_TYPE value {rawPtr}.");
                }
                stmt.ActiveArd.BindType = rowBindType;
                stmt.ActiveArd.BumpGeneration();
                return SQL_SUCCESS;

            case SQL_ATTR_ROW_BIND_OFFSET_PTR:
                stmt.ActiveArd.BindOffsetPtr = rawPtr;
                stmt.ActiveArd.BumpGeneration();
                return SQL_SUCCESS;

            case SQL_ATTR_ROW_OPERATION_PTR:
                stmt.ActiveArd.ArrayStatusPtr = rawPtr;
                stmt.ActiveArd.BumpGeneration();
                return SQL_SUCCESS;

            // IRD-mirrored attributes.
            case SQL_ATTR_ROW_STATUS_PTR:
                stmt.ImplicitIrd.ArrayStatusPtr = rawPtr;
                stmt.ImplicitIrd.BumpGeneration();
                return SQL_SUCCESS;

            case SQL_ATTR_ROWS_FETCHED_PTR:
                stmt.ImplicitIrd.RowsProcessedPtr = rawPtr;
                stmt.ImplicitIrd.BumpGeneration();
                return SQL_SUCCESS;

            // APD-mirrored attributes.
            case SQL_ATTR_PARAMSET_SIZE:
                if (rawULen == 0)
                {
                    return stmt.Diagnostics.PostError("HY024", 0, "SQL_ATTR_PARAMSET_SIZE must be >= 1.");
                }
                if (rawULen > 1)
                {
                    // W-L6 / r-odbc-1-dm/odbc-txn-cancel-and-dml-accdb: ACEODBC refuses SQL_ATTR_PARAMSET_SIZE > 1 with HYC00 (native 106).
                    return stmt.Diagnostics.PostError("HYC00", 106, "Optional feature not implemented");
                }
                stmt.ActiveApd.ArraySize = rawULen;
                stmt.ActiveApd.BumpGeneration();
                return SQL_SUCCESS;

            case SQL_ATTR_PARAM_BIND_TYPE:
                if (!TryReadUIntValue(valuePtr, out uint paramBindType))
                {
                    return stmt.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_PARAM_BIND_TYPE value {rawPtr}.");
                }
                stmt.ActiveApd.BindType = paramBindType;
                stmt.ActiveApd.BumpGeneration();
                return SQL_SUCCESS;

            case SQL_ATTR_PARAM_BIND_OFFSET_PTR:
                stmt.ActiveApd.BindOffsetPtr = rawPtr;
                stmt.ActiveApd.BumpGeneration();
                return SQL_SUCCESS;

            case SQL_ATTR_PARAM_OPERATION_PTR:
                stmt.ActiveApd.ArrayStatusPtr = rawPtr;
                stmt.ActiveApd.BumpGeneration();
                return SQL_SUCCESS;

            // IPD-mirrored attributes.
            case SQL_ATTR_PARAM_STATUS_PTR:
                stmt.ImplicitIpd.ArrayStatusPtr = rawPtr;
                stmt.ImplicitIpd.BumpGeneration();
                return SQL_SUCCESS;

            case SQL_ATTR_PARAMS_PROCESSED_PTR:
                stmt.ImplicitIpd.RowsProcessedPtr = rawPtr;
                stmt.ImplicitIpd.BumpGeneration();
                return SQL_SUCCESS;

            // Cursor / statement attributes (cannot change cursor configuration while a cursor is open).
            // W-L6 / R-ODBC-1 / BUG-ODBC-ATTR-EFFECTS: refuse non-default values for unimplemented statement
            // attributes with HYC00 (Optional feature not implemented) rather than silently storing them.
            case SQL_ATTR_CURSOR_TYPE:
                if (stmt.State == OdbcStatementState.CursorOpen)
                {
                    return stmt.Diagnostics.PostError("24000", 0, "Invalid cursor state: cannot change SQL_ATTR_CURSOR_TYPE while cursor is open.");
                }
                if (!TryReadUIntValue(valuePtr, out uint cursorType) ||
                    cursorType is not (SQL_CURSOR_FORWARD_ONLY or SQL_CURSOR_KEYSET_DRIVEN or SQL_CURSOR_DYNAMIC or SQL_CURSOR_STATIC))
                {
                    return stmt.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_CURSOR_TYPE value {rawULen}.");
                }
                if (cursorType is SQL_CURSOR_KEYSET_DRIVEN or SQL_CURSOR_DYNAMIC)
                {
                    stmt.LastRefusalReason = $"NotModelled.OdbcStmtAttrCursorType({cursorType})";
                    return stmt.Diagnostics.PostError(
                        "HYC00",
                        0,
                        $"SQL_ATTR_CURSOR_TYPE value {cursorType} is not implemented; only SQL_CURSOR_FORWARD_ONLY and SQL_CURSOR_STATIC are supported.");
                }
                stmt.CursorType = cursorType;
                stmt.CursorScrollable = cursorType == SQL_CURSOR_FORWARD_ONLY ? SQL_NONSCROLLABLE : SQL_SCROLLABLE;
                return SQL_SUCCESS;

            case SQL_ATTR_CURSOR_SCROLLABLE:
                if (stmt.State == OdbcStatementState.CursorOpen)
                {
                    return stmt.Diagnostics.PostError("24000", 0, "Invalid cursor state: cannot change SQL_ATTR_CURSOR_SCROLLABLE while cursor is open.");
                }
                if (!TryReadUIntValue(valuePtr, out uint scrollable) ||
                    scrollable is not (SQL_NONSCROLLABLE or SQL_SCROLLABLE))
                {
                    return stmt.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_CURSOR_SCROLLABLE value {rawULen}.");
                }
                stmt.CursorScrollable = scrollable;
                stmt.CursorType = scrollable == SQL_NONSCROLLABLE ? SQL_CURSOR_FORWARD_ONLY : SQL_CURSOR_STATIC;
                return SQL_SUCCESS;

            case SQL_ATTR_CURSOR_SENSITIVITY:
                if (stmt.State == OdbcStatementState.CursorOpen)
                {
                    return stmt.Diagnostics.PostError("24000", 0, "Invalid cursor state: cannot change SQL_ATTR_CURSOR_SENSITIVITY while cursor is open.");
                }
                if (!TryReadUIntValue(valuePtr, out uint sensitivity) ||
                    sensitivity is not (SQL_UNSPECIFIED or SQL_INSENSITIVE or SQL_SENSITIVE))
                {
                    return stmt.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_CURSOR_SENSITIVITY value {rawULen}.");
                }
                if (sensitivity != SQL_UNSPECIFIED)
                {
                    stmt.LastRefusalReason = $"NotModelled.OdbcStmtAttrCursorSensitivity({sensitivity})";
                    return stmt.Diagnostics.PostError(
                        "HYC00",
                        0,
                        $"SQL_ATTR_CURSOR_SENSITIVITY value {sensitivity} is not implemented; only SQL_UNSPECIFIED is supported.");
                }
                stmt.CursorSensitivity = SQL_UNSPECIFIED;
                return SQL_SUCCESS;

            case SQL_ATTR_CONCURRENCY:
                if (stmt.State == OdbcStatementState.CursorOpen)
                {
                    return stmt.Diagnostics.PostError("24000", 0, "Invalid cursor state: cannot change SQL_ATTR_CONCURRENCY while cursor is open.");
                }
                if (!TryReadUIntValue(valuePtr, out uint concurrency) ||
                    concurrency is not (SQL_CONCUR_READ_ONLY or SQL_CONCUR_LOCK or SQL_CONCUR_ROWVER or SQL_CONCUR_VALUES))
                {
                    return stmt.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_CONCURRENCY value {rawULen}.");
                }
                if (concurrency != SQL_CONCUR_READ_ONLY)
                {
                    stmt.LastRefusalReason = $"NotModelled.OdbcStmtAttrConcurrency({concurrency})";
                    return stmt.Diagnostics.PostError(
                        "HYC00",
                        0,
                        $"SQL_ATTR_CONCURRENCY value {concurrency} is not implemented; only SQL_CONCUR_READ_ONLY is supported.");
                }
                stmt.Concurrency = SQL_CONCUR_READ_ONLY;
                return SQL_SUCCESS;

            case SQL_ATTR_MAX_ROWS:
                stmt.MaxRows = rawULen;
                return SQL_SUCCESS;

            case SQL_ATTR_MAX_LENGTH:
                if (rawULen != 0)
                {
                    stmt.LastRefusalReason = $"NotModelled.OdbcStmtAttrMaxLength({rawULen})";
                    return stmt.Diagnostics.PostError(
                        "HYC00",
                        0,
                        $"Non-zero SQL_ATTR_MAX_LENGTH ({rawULen}) is not implemented; only 0 (no limit) is supported.");
                }
                stmt.MaxLength = 0;
                return SQL_SUCCESS;

            case SQL_ATTR_NOSCAN:
                if (!TryReadUIntValue(valuePtr, out uint noscan) ||
                    noscan is not (SQL_NOSCAN_OFF or SQL_NOSCAN_ON))
                {
                    return stmt.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_NOSCAN value {rawULen}.");
                }
                // W-L6 / r-odbc-1-dm/odbc-abi-desc-and-stmt-attrs-accdb: ACEODBC accepts both SQL_NOSCAN_OFF (0) and SQL_NOSCAN_ON (1).
                stmt.Noscan = noscan;
                return SQL_SUCCESS;

            case SQL_ATTR_QUERY_TIMEOUT:
                if (rawULen != 0)
                {
                    stmt.LastRefusalReason = $"NotModelled.OdbcStmtAttrQueryTimeout({rawULen})";
                    return stmt.Diagnostics.PostError(
                        "HYC00",
                        0,
                        $"Non-zero SQL_ATTR_QUERY_TIMEOUT ({rawULen}) is not implemented; only 0 (no timeout) is supported.");
                }
                stmt.QueryTimeout = 0;
                return SQL_SUCCESS;

            case SQL_ATTR_RETRIEVE_DATA:
                if (!TryReadUIntValue(valuePtr, out uint retrieveData) ||
                    retrieveData is not (SQL_RD_OFF or SQL_RD_ON))
                {
                    return stmt.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_RETRIEVE_DATA value {rawULen}.");
                }
                stmt.RetrieveData = retrieveData;
                return SQL_SUCCESS;

            case SQL_ATTR_USE_BOOKMARKS:
                if (stmt.State == OdbcStatementState.CursorOpen)
                {
                    return stmt.Diagnostics.PostError("24000", 0, "Invalid cursor state: cannot change SQL_ATTR_USE_BOOKMARKS while cursor is open.");
                }
                if (!TryReadUIntValue(valuePtr, out uint useBookmarks) ||
                    useBookmarks is not (SQL_UB_OFF or SQL_UB_FIXED or SQL_UB_VARIABLE))
                {
                    return stmt.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_USE_BOOKMARKS value {rawULen}.");
                }
                if (useBookmarks != SQL_UB_OFF)
                {
                    stmt.LastRefusalReason = $"NotModelled.OdbcStmtAttrUseBookmarks({useBookmarks})";
                    return stmt.Diagnostics.PostError(
                        "HYC00",
                        0,
                        $"SQL_ATTR_USE_BOOKMARKS value {useBookmarks} is not implemented; only SQL_UB_OFF is supported.");
                }
                stmt.UseBookmarks = SQL_UB_OFF;
                return SQL_SUCCESS;

            case SQL_ATTR_ENABLE_AUTO_IPD:
                if (!TryReadUIntValue(valuePtr, out uint autoIpd) ||
                    autoIpd is not ((uint)SQL_FALSE or (uint)SQL_TRUE))
                {
                    return stmt.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_ENABLE_AUTO_IPD value {rawULen}.");
                }
                if (autoIpd == (uint)SQL_TRUE)
                {
                    stmt.LastRefusalReason = "NotModelled.OdbcAutoIpd";
                    return stmt.Diagnostics.PostError("HYC00", 0, "Automatic IPD population is not supported (SQL_ATTR_AUTO_IPD is SQL_FALSE).");
                }
                stmt.EnableAutoIpd = (uint)SQL_FALSE;
                return SQL_SUCCESS;

            case SQL_ATTR_METADATA_ID:
                if (!TryReadUIntValue(valuePtr, out uint stmtMetaId) ||
                    stmtMetaId is not ((uint)SQL_FALSE or (uint)SQL_TRUE))
                {
                    return stmt.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_METADATA_ID value {rawULen}.");
                }
                // W-L6 / r-odbc-1-dm/odbc-abi-desc-and-stmt-attrs-accdb: ACEODBC refuses SQL_ATTR_METADATA_ID (both SQL_FALSE and SQL_TRUE) with HYC00 (native 106).
                return stmt.Diagnostics.PostError("HYC00", 106, "Optional feature not implemented");

            case SQL_ATTR_ASYNC_ENABLE:
                if (!TryReadUIntValue(valuePtr, out uint asyncEnable))
                {
                    return stmt.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_ASYNC_ENABLE value {rawULen}.");
                }
                if (asyncEnable == SQL_ASYNC_ENABLE_OFF)
                {
                    stmt.AsyncEnable = SQL_ASYNC_ENABLE_OFF;
                    return SQL_SUCCESS;
                }
                if (asyncEnable == SQL_ASYNC_ENABLE_ON)
                {
                    stmt.LastRefusalReason = "NotModelled.OdbcAsyncStatement";
                    return stmt.Diagnostics.PostError("HYC00", 0, "Asynchronous statement execution is not implemented.");
                }
                return stmt.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_ASYNC_ENABLE value {asyncEnable}.");

            case SQL_ATTR_FETCH_BOOKMARK_PTR:
                if (rawPtr != 0)
                {
                    stmt.LastRefusalReason = "NotModelled.OdbcStmtAttrFetchBookmarkPtr";
                    return stmt.Diagnostics.PostError(
                        "HYC00",
                        0,
                        "Non-null SQL_ATTR_FETCH_BOOKMARK_PTR is not implemented; bookmark fetch is not supported.");
                }
                stmt.FetchBookmarkPtr = 0;
                return SQL_SUCCESS;

            case SQL_ATTR_KEYSET_SIZE:
                if (rawULen != 0)
                {
                    stmt.LastRefusalReason = $"NotModelled.OdbcStmtAttrKeysetSize({rawULen})";
                    return stmt.Diagnostics.PostError(
                        "HYC00",
                        0,
                        $"Non-zero SQL_ATTR_KEYSET_SIZE ({rawULen}) is not implemented; keyset cursors are not supported.");
                }
                stmt.KeysetSize = 0;
                return SQL_SUCCESS;

            case SQL_ATTR_SIMULATE_CURSOR:
                if (stmt.State == OdbcStatementState.CursorOpen)
                {
                    return stmt.Diagnostics.PostError("24000", 0, "Invalid cursor state: cannot change SQL_ATTR_SIMULATE_CURSOR while cursor is open.");
                }
                if (!TryReadUIntValue(valuePtr, out uint simCursor) ||
                    simCursor is not (SQL_SC_NON_UNIQUE or SQL_SC_TRY_UNIQUE or SQL_SC_UNIQUE))
                {
                    return stmt.Diagnostics.PostError("HY024", 0, $"Invalid SQL_ATTR_SIMULATE_CURSOR value {rawULen}.");
                }
                if (simCursor != SQL_SC_NON_UNIQUE)
                {
                    stmt.LastRefusalReason = $"NotModelled.OdbcStmtAttrSimulateCursor({simCursor})";
                    return stmt.Diagnostics.PostError(
                        "HYC00",
                        0,
                        $"SQL_ATTR_SIMULATE_CURSOR value {simCursor} is not implemented; only SQL_SC_NON_UNIQUE is supported.");
                }
                stmt.SimulateCursor = SQL_SC_NON_UNIQUE;
                return SQL_SUCCESS;

            case SQL_ATTR_ROW_NUMBER:
                return stmt.Diagnostics.PostError("HY092", 0, "SQL_ATTR_ROW_NUMBER is read-only.");

            default:
                return stmt.Diagnostics.PostError("HY092", 0, $"Invalid statement attribute {attribute}.");
        }
    }

    public static short GetDescFieldW(
        nint hDesc,
        short recNumber,
        short fieldIdentifier,
        void* valuePtr,
        int bufferLengthBytes,
        int* stringLengthPtr)
    {
        if (!Handles.TryGet(SQL_HANDLE_DESC, hDesc, out OdbcDescriptorHandle? desc) || desc is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return desc.GetFieldW(recNumber, fieldIdentifier, valuePtr, bufferLengthBytes, stringLengthPtr);
    }

    public static short SetDescFieldW(
        nint hDesc,
        short recNumber,
        short fieldIdentifier,
        void* valuePtr,
        int bufferLengthBytes)
    {
        if (!Handles.TryGet(SQL_HANDLE_DESC, hDesc, out OdbcDescriptorHandle? desc) || desc is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return desc.SetFieldW(recNumber, fieldIdentifier, valuePtr, bufferLengthBytes);
    }

    public static short GetDescRecW(
        nint hDesc,
        short recNumber,
        ushort* name,
        short bufferLengthChars,
        short* stringLengthPtr,
        short* typePtr,
        short* subTypePtr,
        nint* lengthPtr,
        short* precisionPtr,
        short* scalePtr,
        short* nullablePtr)
    {
        if (!Handles.TryGet(SQL_HANDLE_DESC, hDesc, out OdbcDescriptorHandle? desc) || desc is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return desc.GetRecW(
            recNumber,
            name,
            bufferLengthChars,
            stringLengthPtr,
            typePtr,
            subTypePtr,
            lengthPtr,
            precisionPtr,
            scalePtr,
            nullablePtr);
    }

    public static short SetDescRec(
        nint hDesc,
        short recNumber,
        short type,
        short subType,
        nint length,
        short precision,
        short scale,
        void* dataPtr,
        nint* stringLengthPtr,
        nint* indicatorPtr)
    {
        if (!Handles.TryGet(SQL_HANDLE_DESC, hDesc, out OdbcDescriptorHandle? desc) || desc is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return desc.SetRec(
            recNumber,
            type,
            subType,
            length,
            precision,
            scale,
            dataPtr,
            stringLengthPtr,
            indicatorPtr);
    }

    public static short CopyDesc(nint sourceDescHandle, nint targetDescHandle)
    {
        if (!Handles.TryGet(SQL_HANDLE_DESC, sourceDescHandle, out OdbcDescriptorHandle? source) || source is null)
        {
            return SQL_INVALID_HANDLE;
        }
        if (!Handles.TryGet(SQL_HANDLE_DESC, targetDescHandle, out OdbcDescriptorHandle? target) || target is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return target.CopyFrom(source);
    }

    // -------------------------------------------------------------------------
    // W-L6/bound-query-streams (nn75): Query prepare/execute/metadata/binding,
    // row & parameter arrays, SQLGetData streaming, and SQL_DATA_AT_EXEC.
    // -------------------------------------------------------------------------

    public static short PrepareW(nint hStmt, ushort* statementText, int textLengthChars)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcStatementExecutor.PrepareW(stmt, statementText, textLengthChars);
    }

    public static short ExecDirectW(nint hStmt, ushort* statementText, int textLengthChars)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcStatementExecutor.ExecDirectW(stmt, statementText, textLengthChars);
    }

    public static short Execute(nint hStmt)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcStatementExecutor.Execute(stmt);
    }

    public static short BindCol(
        nint hStmt,
        ushort columnNumber,
        short targetType,
        void* targetValuePtr,
        nint bufferLength,
        nint* strLenOrIndPtr)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcStatementExecutor.BindCol(stmt, columnNumber, targetType, targetValuePtr, bufferLength, strLenOrIndPtr);
    }

    public static short BindParameter(
        nint hStmt,
        ushort parameterNumber,
        short inputOutputType,
        short valueType,
        short parameterType,
        nuint columnSize,
        short decimalDigits,
        void* parameterValuePtr,
        nint bufferLength,
        nint* strLenOrIndPtr)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcStatementExecutor.BindParameter(
            stmt,
            parameterNumber,
            inputOutputType,
            valueType,
            parameterType,
            columnSize,
            decimalDigits,
            parameterValuePtr,
            bufferLength,
            strLenOrIndPtr);
    }

    public static short NumResultCols(nint hStmt, short* columnCountPtr)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcStatementExecutor.NumResultCols(stmt, columnCountPtr);
    }

    public static short DescribeColW(
        nint hStmt,
        ushort columnNumber,
        ushort* columnName,
        short bufferLengthChars,
        short* nameLengthPtrChars,
        short* dataTypePtr,
        nuint* columnSizePtr,
        short* decimalDigitsPtr,
        short* nullablePtr)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcStatementExecutor.DescribeColW(
            stmt,
            columnNumber,
            columnName,
            bufferLengthChars,
            nameLengthPtrChars,
            dataTypePtr,
            columnSizePtr,
            decimalDigitsPtr,
            nullablePtr);
    }

    public static short ColAttributeW(
        nint hStmt,
        ushort columnNumber,
        ushort fieldIdentifier,
        void* characterAttributePtr,
        short bufferLengthBytes,
        short* stringLengthPtrBytes,
        nint* numericAttributePtr)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcStatementExecutor.ColAttributeW(
            stmt,
            columnNumber,
            fieldIdentifier,
            characterAttributePtr,
            bufferLengthBytes,
            stringLengthPtrBytes,
            numericAttributePtr);
    }

    public static short NumParams(nint hStmt, short* parameterCountPtr)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcStatementExecutor.NumParams(stmt, parameterCountPtr);
    }

    public static short DescribeParam(
        nint hStmt,
        ushort parameterNumber,
        short* dataTypePtr,
        nuint* parameterSizePtr,
        short* decimalDigitsPtr,
        short* nullablePtr)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcStatementExecutor.DescribeParam(
            stmt,
            parameterNumber,
            dataTypePtr,
            parameterSizePtr,
            decimalDigitsPtr,
            nullablePtr);
    }

    public static short RowCount(nint hStmt, nint* rowCountPtr)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcStatementExecutor.RowCount(stmt, rowCountPtr);
    }

    public static short Fetch(nint hStmt)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcStatementExecutor.Fetch(stmt);
    }

    public static short FetchScroll(nint hStmt, short fetchOrientation, nint fetchOffset)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcStatementExecutor.FetchScroll(stmt, fetchOrientation, fetchOffset);
    }

    public static short GetData(
        nint hStmt,
        ushort columnNumber,
        short targetType,
        void* targetValuePtr,
        nint bufferLength,
        nint* strLenOrIndPtr)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcStatementExecutor.GetData(stmt, columnNumber, targetType, targetValuePtr, bufferLength, strLenOrIndPtr);
    }

    public static short ParamData(nint hStmt, nint* valuePtrPtr)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcStatementExecutor.ParamData(stmt, valuePtrPtr);
    }

    public static short PutData(nint hStmt, void* dataPtr, nint strLenOrInd)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcStatementExecutor.PutData(stmt, dataPtr, strLenOrInd);
    }

    public static short MoreResults(nint hStmt)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcStatementExecutor.MoreResults(stmt);
    }

    // -------------------------------------------------------------------------
    // W-L6/mutation-transaction-cancel (p2bs): Transactions and cancellation.
    // -------------------------------------------------------------------------

    public static short EndTran(short handleType, nint handle, short completionType) =>
        OdbcTransactionManager.EndTran(Handles, handleType, handle, completionType);

    public static short Cancel(nint hStmt)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcCancellationManager.CancelStatement(stmt);
    }

    public static short CancelHandle(short handleType, nint inputHandle) =>
        OdbcCancellationManager.CancelHandle(Handles, handleType, inputHandle);

    public static short SetPos(nint hStmt, nuint rowNumber, ushort operation, ushort lockType)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcStatementExecutor.SetPos(stmt, rowNumber, operation, lockType);
    }

    public static short TablesW(
        nint hStmt,
        ushort* catalogName,
        short nameLength1,
        ushort* schemaName,
        short nameLength2,
        ushort* tableName,
        short nameLength3,
        ushort* tableType,
        short nameLength4)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcCatalog.TablesW(stmt, catalogName, nameLength1, schemaName, nameLength2, tableName, nameLength3, tableType, nameLength4);
    }

    public static short ColumnsW(
        nint hStmt,
        ushort* catalogName,
        short nameLength1,
        ushort* schemaName,
        short nameLength2,
        ushort* tableName,
        short nameLength3,
        ushort* columnName,
        short nameLength4)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcCatalog.ColumnsW(stmt, catalogName, nameLength1, schemaName, nameLength2, tableName, nameLength3, columnName, nameLength4);
    }

    public static short StatisticsW(
        nint hStmt,
        ushort* catalogName,
        short nameLength1,
        ushort* schemaName,
        short nameLength2,
        ushort* tableName,
        short nameLength3,
        ushort unique,
        ushort reserved)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcCatalog.StatisticsW(stmt, catalogName, nameLength1, schemaName, nameLength2, tableName, nameLength3, unique, reserved);
    }

    public static short GetTypeInfoW(nint hStmt, short dataType)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcCatalog.GetTypeInfoW(stmt, dataType);
    }

    public static short SpecialColumnsW(
        nint hStmt,
        ushort identifierType,
        ushort* catalogName,
        short nameLength1,
        ushort* schemaName,
        short nameLength2,
        ushort* tableName,
        short nameLength3,
        ushort scope,
        ushort nullable)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcCatalog.SpecialColumnsW(stmt, identifierType, catalogName, nameLength1, schemaName, nameLength2, tableName, nameLength3, scope, nullable);
    }

    public static short ProceduresW(
        nint hStmt,
        ushort* catalogName,
        short nameLength1,
        ushort* schemaName,
        short nameLength2,
        ushort* procName,
        short nameLength3)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcCatalog.ProceduresW(stmt, catalogName, nameLength1, schemaName, nameLength2, procName, nameLength3);
    }

    public static short ProcedureColumnsW(
        nint hStmt,
        ushort* catalogName,
        short nameLength1,
        ushort* schemaName,
        short nameLength2,
        ushort* procName,
        short nameLength3,
        ushort* columnName,
        short nameLength4)
    {
        if (!Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt) || stmt is null)
        {
            return SQL_INVALID_HANDLE;
        }
        return OdbcCatalog.ProcedureColumnsW(stmt, catalogName, nameLength1, schemaName, nameLength2, procName, nameLength3, columnName, nameLength4);
    }

    /// <summary>
    /// Internal test-cleanup helper to release OS file handles when a fault-injection test deliberately leaves
    /// a connection permanently <see cref="OdbcConnectionState.Unresolved"/> without recovery.
    /// Never exposed via public <c>SQLDisconnect</c> or <c>SQLFreeHandle</c>.
    /// </summary>
    internal static void AbandonUnresolvedConnectionForDispose(nint hDbc)
    {
        if (!Handles.TryGet(SQL_HANDLE_DBC, hDbc, out OdbcConnectionHandle? dbc) || dbc is null)
        {
            return;
        }
        dbc.CloseAllChildrenOnDisconnect(Handles);
        dbc.CloseDatabase(skipCloseCommit: true);
        dbc.ParentEnvironment.UnregisterConnection(dbc);
        Handles.Unregister(dbc);
    }

    private static short AssociateApplicationDescriptor(OdbcStatementHandle stmt, bool isArd, nint descHandleValue)
    {
        // SQL_NULL_HANDLE reverts to the statement's original automatic descriptor.
        if (descHandleValue == SQL_NULL_HANDLE)
        {
            if (isArd)
            {
                stmt.SetActiveArd(null);
            }
            else
            {
                stmt.SetActiveApd(null);
            }
            return SQL_SUCCESS;
        }

        if (!Handles.TryGet(SQL_HANDLE_DESC, descHandleValue, out OdbcDescriptorHandle? desc) || desc is null)
        {
            return stmt.Diagnostics.PostError("HY024", 0, "Invalid descriptor handle value.");
        }

        OdbcDescriptorHandle ownImplicit = isArd ? stmt.ImplicitArd : stmt.ImplicitApd;
        if (ReferenceEquals(desc, ownImplicit))
        {
            if (isArd)
            {
                stmt.SetActiveArd(null);
            }
            else
            {
                stmt.SetActiveApd(null);
            }
            return SQL_SUCCESS;
        }

        if (desc.IsAutomatic)
        {
            return stmt.Diagnostics.PostError(
                "HY017",
                0,
                "Invalid use of an automatically allocated descriptor handle.");
        }

        if (!ReferenceEquals(desc.ParentConnection, stmt.ParentConnection))
        {
            return stmt.Diagnostics.PostError(
                "HY024",
                0,
                "Invalid attribute value: descriptor handle belongs to a different connection.");
        }

        if (isArd)
        {
            stmt.SetActiveArd(desc);
        }
        else
        {
            stmt.SetActiveApd(desc);
        }
        return SQL_SUCCESS;
    }

    private static bool TryResolveParentForAlloc(short handleType, nint inputHandle, out OdbcHandle? parent)
    {
        short parentType = handleType switch
        {
            SQL_HANDLE_DBC => SQL_HANDLE_ENV,
            SQL_HANDLE_STMT => SQL_HANDLE_DBC,
            SQL_HANDLE_DESC => SQL_HANDLE_DBC,
            _ => 0,
        };
        if (parentType == 0)
        {
            parent = null;
            return false;
        }
        return Handles.TryGet(parentType, inputHandle, out parent);
    }

    private static bool IsAdmittedDriverName(string driver) =>
        driver.Equals("CalcDb ODBC Driver", StringComparison.OrdinalIgnoreCase) ||
        driver.Equals("CalcDb.dll", StringComparison.OrdinalIgnoreCase) ||
        driver.Equals("Microsoft Access Driver (*.mdb, *.accdb)", StringComparison.OrdinalIgnoreCase) ||
        driver.Equals("Microsoft Access Driver (*.mdb)", StringComparison.OrdinalIgnoreCase);

    private static bool IsAdmittedUserId(string uid) =>
        uid.Length == 0 || uid.Equals("Admin", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeDatabaseFilePath(string value) =>
        value.EndsWith(".accdb", StringComparison.OrdinalIgnoreCase) ||
        value.EndsWith(".mdb", StringComparison.OrdinalIgnoreCase) ||
        value.IndexOfAny(['\\', '/', ':']) >= 0;

    private static short WriteInfoString(
        OdbcConnectionHandle dbc,
        string value,
        void* infoValuePtr,
        short bufferLengthBytes,
        short* stringLengthPtr)
    {
        bool truncated = WriteUnicodeBytesSmallInt(value, infoValuePtr, bufferLengthBytes, stringLengthPtr);
        return truncated
            ? dbc.Diagnostics.PostWarning("01004", 0, "String data, right truncated.")
            : SQL_SUCCESS;
    }

    private static short WriteInfoUShort(ushort value, void* infoValuePtr, short* stringLengthPtr)
    {
        if (infoValuePtr is not null)
        {
            *(ushort*)infoValuePtr = value;
        }
        if (stringLengthPtr is not null)
        {
            *stringLengthPtr = sizeof(ushort);
        }
        return SQL_SUCCESS;
    }

    private static short WriteInfoUInt(uint value, void* infoValuePtr, short* stringLengthPtr)
    {
        if (infoValuePtr is not null)
        {
            *(uint*)infoValuePtr = value;
        }
        if (stringLengthPtr is not null)
        {
            *stringLengthPtr = sizeof(uint);
        }
        return SQL_SUCCESS;
    }

    private static void WriteIntAttr(int value, void* valuePtr, int* stringLengthPtr)
    {
        if (valuePtr is not null)
        {
            *(int*)valuePtr = value;
        }
        if (stringLengthPtr is not null)
        {
            *stringLengthPtr = sizeof(int);
        }
    }

    private static void WriteUIntAttr(uint value, void* valuePtr, int* stringLengthPtr)
    {
        if (valuePtr is not null)
        {
            *(uint*)valuePtr = value;
        }
        if (stringLengthPtr is not null)
        {
            *stringLengthPtr = sizeof(uint);
        }
    }

    private static void WriteULenAttr(nuint value, void* valuePtr, int* stringLengthPtr)
    {
        if (valuePtr is not null)
        {
            *(nuint*)valuePtr = value;
        }
        if (stringLengthPtr is not null)
        {
            *stringLengthPtr = sizeof(nuint);
        }
    }

    private static void WritePointerAttr(nint value, void* valuePtr, int* stringLengthPtr)
    {
        if (valuePtr is not null)
        {
            *(nint*)valuePtr = value;
        }
        if (stringLengthPtr is not null)
        {
            *stringLengthPtr = sizeof(nint);
        }
    }

    private static readonly ushort[] SupportedFunctionIds =
    [
        SQL_API_SQLALLOCHANDLE,
        SQL_API_SQLBINDCOL,
        SQL_API_SQLBINDPARAMETER,
        SQL_API_SQLCANCEL,
        SQL_API_SQLCANCELHANDLE,
        SQL_API_SQLCLOSECURSOR,
        SQL_API_SQLCOLATTRIBUTE,
        SQL_API_SQLCOLUMNS,
        SQL_API_SQLCONNECT,
        SQL_API_SQLCOPYDESC,
        SQL_API_SQLDESCRIBECOL,
        SQL_API_SQLDESCRIBEPARAM,
        SQL_API_SQLDISCONNECT,
        SQL_API_SQLDRIVERCONNECT,
        SQL_API_SQLENDTRAN,
        SQL_API_SQLEXECDIRECT,
        SQL_API_SQLEXECUTE,
        SQL_API_SQLFETCH,
        SQL_API_SQLFETCHSCROLL,
        SQL_API_SQLFREEHANDLE,
        SQL_API_SQLFREESTMT,
        SQL_API_SQLGETCONNECTATTR,
        SQL_API_SQLGETDATA,
        SQL_API_SQLGETDESCFIELD,
        SQL_API_SQLGETDESCREC,
        SQL_API_SQLGETDIAGFIELD,
        SQL_API_SQLGETDIAGREC,
        SQL_API_SQLGETENVATTR,
        SQL_API_SQLGETFUNCTIONS,
        SQL_API_SQLGETINFO,
        SQL_API_SQLGETSTMTATTR,
        SQL_API_SQLGETTYPEINFO,
        SQL_API_SQLMORERESULTS,
        SQL_API_SQLNUMPARAMS,
        SQL_API_SQLNUMRESULTCOLS,
        SQL_API_SQLPARAMDATA,
        SQL_API_SQLPREPARE,
        SQL_API_SQLPROCEDURECOLUMNS,
        SQL_API_SQLPROCEDURES,
        SQL_API_SQLPUTDATA,
        SQL_API_SQLROWCOUNT,
        SQL_API_SQLSETCONNECTATTR,
        SQL_API_SQLSETDESCFIELD,
        SQL_API_SQLSETDESCREC,
        SQL_API_SQLSETENVATTR,
        SQL_API_SQLSETPOS,
        SQL_API_SQLSETSTMTATTR,
        SQL_API_SQLSPECIALCOLUMNS,
        SQL_API_SQLSTATISTICS,
        SQL_API_SQLTABLES,
    ];

    private static bool IsSupportedFunction(ushort id)
    {
        foreach (ushort supported in SupportedFunctionIds)
        {
            if (supported == id)
            {
                return true;
            }
        }
        return false;
    }
}
