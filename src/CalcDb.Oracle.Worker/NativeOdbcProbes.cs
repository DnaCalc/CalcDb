using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CalcDb.Evidence;

namespace CalcDb.Oracle.Worker;

/// <summary>
/// Direct Windows x64 <c>odbc32.dll</c> Driver Manager + <c>ACEODBC.DLL</c> ground-truth oracle probes
/// (Book v1.2 P0.1: <c>ODBC-LOAD</c>, <c>ODBC-STATE</c>, <c>ODBC-DIAG</c>, <c>ODBC-ABI</c>, <c>ODBC-DESC</c>,
/// <c>ODBC-FETCH</c>, <c>ODBC-ARRAY</c>, <c>ODBC-GETDATA</c>, <c>ODBC-NEEDDATA</c>, <c>ODBC-TXN</c>,
/// <c>ODBC-CANCEL</c>, and all 9 mandatory ODBC catalog functions).
/// </summary>
internal static unsafe class NativeOdbcProbes
{
    private const string DriverPrefix = "Driver={Microsoft Access Driver (*.mdb, *.accdb)};";

    // Handle types
    private const short SQL_HANDLE_ENV = 1;
    private const short SQL_HANDLE_DBC = 2;
    private const short SQL_HANDLE_STMT = 3;
    private const short SQL_HANDLE_DESC = 4;

    // Return codes
    private const short SQL_SUCCESS = 0;
    private const short SQL_SUCCESS_WITH_INFO = 1;
    private const short SQL_STILL_EXECUTING = 2;
    private const short SQL_NEED_DATA = 99;
    private const short SQL_NO_DATA = 100;
    private const short SQL_ERROR = -1;
    private const short SQL_INVALID_HANDLE = -2;

    // Special lengths
    private const short SQL_NTS = -3;
    private const long SQL_NULL_DATA = -1;
    private const long SQL_DATA_AT_EXEC = -2;
    private const long SQL_NO_TOTAL = -4;
    private const long SQL_LEN_DATA_AT_EXEC_OFFSET = -100;

    // Env attrs
    private const int SQL_ATTR_ODBC_VERSION = 200;
    private const int SQL_ATTR_OUTPUT_NTS = 10001;
    private const int SQL_OV_ODBC2 = 2;
    private const int SQL_OV_ODBC3 = 3;
    private const int SQL_OV_ODBC3_80 = 380;

    // Connect attrs
    private const int SQL_ATTR_ACCESS_MODE = 101;
    private const int SQL_ATTR_AUTOCOMMIT = 102;
    private const int SQL_ATTR_ASYNC_ENABLE = 4;
    private const int SQL_ATTR_TXN_ISOLATION = 108;
    private const int SQL_ATTR_CURRENT_CATALOG = 109;
    private const int SQL_AUTOCOMMIT_OFF = 0;
    private const int SQL_AUTOCOMMIT_ON = 1;

    // Stmt attrs
    private const int SQL_ATTR_QUERY_TIMEOUT = 0;
    private const int SQL_ATTR_MAX_ROWS = 1;
    private const int SQL_ATTR_NOSCAN = 2;
    private const int SQL_ATTR_MAX_LENGTH = 3;
    private const int SQL_ATTR_CURSOR_TYPE = 6;
    private const int SQL_ATTR_CONCURRENCY = 7;
    private const int SQL_ATTR_KEYSET_SIZE = 8;
    private const int SQL_ATTR_SIMULATE_CURSOR = 10;
    private const int SQL_ATTR_USE_BOOKMARKS = 12;
    private const int SQL_ATTR_ENABLE_AUTO_IPD = 15;
    private const int SQL_ATTR_FETCH_BOOKMARK_PTR = 16;
    private const int SQL_ATTR_PARAM_BIND_TYPE = 18;
    private const int SQL_ATTR_PARAM_STATUS_PTR = 20;
    private const int SQL_ATTR_PARAMS_PROCESSED_PTR = 21;
    private const int SQL_ATTR_PARAMSET_SIZE = 22;
    private const int SQL_ATTR_ROW_BIND_TYPE = 5;
    private const int SQL_ATTR_ROW_BIND_OFFSET_PTR = 23;
    private const int SQL_ATTR_ROW_STATUS_PTR = 25;
    private const int SQL_ATTR_ROWS_FETCHED_PTR = 26;
    private const int SQL_ATTR_ROW_ARRAY_SIZE = 27;
    private const int SQL_ATTR_CURSOR_SCROLLABLE = -1;
    private const int SQL_ATTR_CURSOR_SENSITIVITY = -2;
    private const int SQL_ATTR_APP_ROW_DESC = 10010;
    private const int SQL_ATTR_APP_PARAM_DESC = 10011;
    private const int SQL_ATTR_IMP_ROW_DESC = 10012;
    private const int SQL_ATTR_IMP_PARAM_DESC = 10013;
    private const int SQL_ATTR_METADATA_ID = 10014;

    // Fetch orientations
    private const short SQL_FETCH_NEXT = 1;
    private const short SQL_FETCH_FIRST = 2;
    private const short SQL_FETCH_LAST = 3;
    private const short SQL_FETCH_PRIOR = 4;
    private const short SQL_FETCH_ABSOLUTE = 5;
    private const short SQL_FETCH_RELATIVE = 6;
    private const short SQL_FETCH_BOOKMARK = 8;

    // C types
    private const short SQL_C_CHAR = 1;
    private const short SQL_C_WCHAR = -8;
    private const short SQL_C_SLONG = -16;
    private const short SQL_C_DOUBLE = 8;
    private const short SQL_C_BINARY = -2;
    private const short SQL_C_VARBOOKMARK = -2;

    // SQL types
    private const short SQL_VARCHAR = 12;
    private const short SQL_WVARCHAR = -9;
    private const short SQL_LONGVARBINARY = -4;
    private const short SQL_INTEGER = 4;
    private const short SQL_ALL_TYPES = 0;

    // Param I/O
    private const short SQL_PARAM_INPUT = 1;
    private const short SQL_PARAM_INPUT_OUTPUT = 2;
    private const short SQL_PARAM_OUTPUT = 4;

    // Completion types
    private const short SQL_COMMIT = 0;
    private const short SQL_ROLLBACK = 1;

    // FreeStmt options
    private const ushort SQL_CLOSE = 0;
    private const ushort SQL_UNBIND = 2;
    private const ushort SQL_RESET_PARAMS = 3;

    // SQLSetPos
    private const ushort SQL_POSITION = 0;
    private const ushort SQL_LOCK_NO_CHANGE = 0;

    // SQL_API_ODBC3_ALL_FUNCTIONS
    private const ushort SQL_API_ODBC3_ALL_FUNCTIONS = 999;

    // Diag fields
    private const short SQL_DIAG_RETURNCODE = 1;
    private const short SQL_DIAG_NUMBER = 2;
    private const short SQL_DIAG_ROW_COUNT = 3;
    private const short SQL_DIAG_SQLSTATE = 4;
    private const short SQL_DIAG_NATIVE = 5;
    private const short SQL_DIAG_MESSAGE_TEXT = 6;
    private const short SQL_DIAG_ROW_NUMBER = -1248;
    private const short SQL_DIAG_COLUMN_NUMBER = -1247;

    // Desc fields
    private const short SQL_DESC_COUNT = 1001;
    private const short SQL_DESC_TYPE = 1002;
    private const short SQL_DESC_LENGTH = 1003;
    private const short SQL_DESC_OCTET_LENGTH_PTR = 1004;
    private const short SQL_DESC_PRECISION = 1005;
    private const short SQL_DESC_SCALE = 1006;
    private const short SQL_DESC_NULLABLE = 1008;
    private const short SQL_DESC_INDICATOR_PTR = 1009;
    private const short SQL_DESC_DATA_PTR = 1010;
    private const short SQL_DESC_NAME = 1011;
    private const short SQL_DESC_OCTET_LENGTH = 1013;
    private const short SQL_DESC_CONCISE_TYPE = 2;
    private const short SQL_DESC_UNSIGNED = 8;
    private const short SQL_DESC_UPDATABLE = 10;
    private const short SQL_DESC_AUTO_UNIQUE_VALUE = 11;
    private const short SQL_DESC_TYPE_NAME = 14;
    private const short SQL_DESC_BASE_COLUMN_NAME = 22;
    private const short SQL_DESC_BASE_TABLE_NAME = 23;

    // Catalog constants
    private const ushort SQL_INDEX_UNIQUE = 0;
    private const ushort SQL_INDEX_ALL = 1;
    private const ushort SQL_QUICK = 0;
    private const ushort SQL_ENSURE = 1;
    private const ushort SQL_BEST_ROWID = 1;
    private const ushort SQL_ROWVER = 2;
    private const ushort SQL_SCOPE_CURROW = 0;
    private const ushort SQL_NULLABLE = 1;

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static NativeProbeEvent Run(int seq, string programPath, NativeApiProbe probe, string attemptDir, Question question)
    {
        var steps = new List<NativeProbeStep>();
        var notes = new List<string>();
        string InputPath(string role)
        {
            FixtureInput fi = question.Inputs.First(i => i.Role == role);
            return Path.Combine(attemptDir, "inputs", fi.FileName);
        }

        switch (probe.Scenario)
        {
            case "load-info-state":
                RunLoadInfoState(steps, InputPath("accdb"), InputPath("mdb"), InputPath("pwd"), attemptDir);
                break;
            case "abi-desc-stmt-attrs":
                RunAbiDescStmtAttrs(steps, InputPath("accdb"));
                break;
            case "fetch-array-getdata-needdata":
                RunFetchArrayGetDataNeedData(steps, InputPath("accdb"));
                break;
            case "txn-cancel-dml":
                RunTxnCancelDml(steps, InputPath("accdb"));
                break;
            case "catalog-functions":
                RunCatalogFunctions(steps, InputPath("accdb"), InputPath("mdb"));
                break;
            default:
                throw new InvalidOperationException($"Unknown odbc32 scenario '{probe.Scenario}'.");
        }

        return new NativeProbeEvent
        {
            Seq = seq,
            ProgramPath = programPath,
            Surface = probe.Surface,
            Scenario = probe.Scenario,
            Steps = steps,
            Notes = notes.Count > 0 ? notes : null,
        };
    }

    private static JsonElement ToJson(object value) => JsonSerializer.SerializeToElement(value, JsonOpts);

    private static string RcName(short rc) => rc switch
    {
        SQL_SUCCESS => "SQL_SUCCESS",
        SQL_SUCCESS_WITH_INFO => "SQL_SUCCESS_WITH_INFO",
        SQL_STILL_EXECUTING => "SQL_STILL_EXECUTING",
        SQL_NEED_DATA => "SQL_NEED_DATA",
        SQL_NO_DATA => "SQL_NO_DATA",
        SQL_ERROR => "SQL_ERROR",
        SQL_INVALID_HANDLE => "SQL_INVALID_HANDLE",
        _ => $"SQLRETURN({rc})",
    };

    private static List<object> ReadDiags(short handleType, nint handle)
    {
        var list = new List<object>();
        char* stateBuf = stackalloc char[16];
        char* msgBuf = stackalloc char[1024];
        for (short rec = 1; rec <= 16; rec++)
        {
            short rc = SQLGetDiagRecW(handleType, handle, rec, stateBuf, out int nativeErr, msgBuf, 1024, out short textLen);
            if (rc is SQL_NO_DATA or SQL_ERROR or SQL_INVALID_HANDLE)
            {
                break;
            }
            string state = new(stateBuf, 0, 5);
            string msg = new(msgBuf, 0, Math.Min(textLen, (short)1023));
            list.Add(new { rec, sqlState = state, nativeError = nativeErr, message = msg });
        }
        return list;
    }

    private static short AllocEnv(int odbcVersion, out nint env)
    {
        short rc = SQLAllocHandle(SQL_HANDLE_ENV, 0, out env);
        if (rc is not (SQL_SUCCESS or SQL_SUCCESS_WITH_INFO))
        {
            return rc;
        }
        return SQLSetEnvAttr(env, SQL_ATTR_ODBC_VERSION, (nint)odbcVersion, 0);
    }

    private static short DriverConnect(nint env, string connStr, out nint dbc, out string outConnStr, out short outLen, out List<object> diags)
    {
        outConnStr = "";
        outLen = 0;
        diags = [];
        short rc = SQLAllocHandle(SQL_HANDLE_DBC, env, out dbc);
        if (rc is not (SQL_SUCCESS or SQL_SUCCESS_WITH_INFO))
        {
            diags = ReadDiags(SQL_HANDLE_ENV, env);
            return rc;
        }
        char* outBuf = stackalloc char[2048];
        fixed (char* inPtr = connStr)
        {
            rc = SQLDriverConnectW(dbc, 0, inPtr, SQL_NTS, outBuf, 2048, out outLen, 0 /* SQL_DRIVER_NOPROMPT */);
        }
        if (rc is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO)
        {
            outConnStr = new string(outBuf, 0, Math.Min(outLen, (short)2047));
        }
        if (rc != SQL_SUCCESS)
        {
            diags = ReadDiags(SQL_HANDLE_DBC, dbc);
        }
        return rc;
    }

    private static void DisconnectAndFree(nint dbc)
    {
        if (dbc != 0)
        {
            _ = SQLDisconnect(dbc);
            _ = SQLFreeHandle(SQL_HANDLE_DBC, dbc);
        }
    }

    // --- Scenario 1: ODBC-LOAD, ODBC-STATE, ODBC-DIAG ---
    private static void RunLoadInfoState(List<NativeProbeStep> steps, string accdbPath, string mdbPath, string pwdPath, string attemptDir)
    {
        // 1. SQLDriversW
        {
            short rc = AllocEnv(SQL_OV_ODBC3_80, out nint env);
            var accessDrivers = new List<object>();
            int totalDrivers = 0;
            if (rc is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO)
            {
                char* descBuf = stackalloc char[512];
                char* attrBuf = stackalloc char[2048];
                ushort dir = 2; // SQL_FETCH_FIRST
                while (true)
                {
                    short drc = SQLDriversW(env, dir, descBuf, 512, out short dLen, attrBuf, 2048, out short aLen);
                    dir = 1; // SQL_FETCH_NEXT
                    if (drc is not (SQL_SUCCESS or SQL_SUCCESS_WITH_INFO))
                    {
                        break;
                    }
                    totalDrivers++;
                    string desc = new(descBuf, 0, Math.Min(dLen, (short)511));
                    if (desc.Contains("Access", StringComparison.OrdinalIgnoreCase))
                    {
                        var attrs = new List<string>();
                        int pos = 0;
                        int max = Math.Min((int)aLen, 2047);
                        while (pos < max && attrBuf[pos] != '\0')
                        {
                            int end = pos;
                            while (end < max && attrBuf[end] != '\0') end++;
                            attrs.Add(new string(attrBuf + pos, 0, end - pos));
                            pos = end + 1;
                        }
                        accessDrivers.Add(new { driver = desc, attributes = attrs });
                    }
                }
                _ = SQLFreeHandle(SQL_HANDLE_ENV, env);
            }
            steps.Add(new NativeProbeStep
            {
                Name = "SQLDriversW",
                Status = RcName(rc),
                ReturnCode = rc,
                Detail = $"total={totalDrivers}, access={accessDrivers.Count}",
                Data = ToJson(new { totalDrivers, accessDrivers }),
            });
        }

        // 2. SQLSetEnvAttr ODBC versions (2, 3, 3.80) and SQL_ATTR_OUTPUT_NTS=FALSE
        {
            var envTests = new List<object>();
            foreach ((string label, int ver) in new[] { ("SQL_OV_ODBC2", SQL_OV_ODBC2), ("SQL_OV_ODBC3", SQL_OV_ODBC3), ("SQL_OV_ODBC3_80", SQL_OV_ODBC3_80) })
            {
                short rcAlloc = SQLAllocHandle(SQL_HANDLE_ENV, 0, out nint env);
                short rcSet = SQLSetEnvAttr(env, SQL_ATTR_ODBC_VERSION, (nint)ver, 0);
                int readBack = 0;
                short rcGet = SQLGetEnvAttr(env, SQL_ATTR_ODBC_VERSION, &readBack, 0, out _);
                short rcConn = DriverConnect(env, $"{DriverPrefix}Dbq={accdbPath};", out nint dbc, out _, out _, out var diags);
                string drvOdbcVer = "";
                if (rcConn is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO)
                {
                    drvOdbcVer = GetInfoString(dbc, 77 /* SQL_DRIVER_ODBC_VER */, out _);
                    DisconnectAndFree(dbc);
                }
                else
                {
                    if (dbc != 0) _ = SQLFreeHandle(SQL_HANDLE_DBC, dbc);
                }
                envTests.Add(new { version = label, requested = ver, setRc = RcName(rcSet), readBack, connectRc = RcName(rcConn), driverOdbcVer = drvOdbcVer, diags });
                _ = SQLFreeHandle(SQL_HANDLE_ENV, env);
            }

            // SQL_ATTR_OUTPUT_NTS = SQL_FALSE (0)
            _ = AllocEnv(SQL_OV_ODBC3_80, out nint envNts);
            short rcNts = SQLSetEnvAttr(envNts, SQL_ATTR_OUTPUT_NTS, 0, 0);
            var ntsDiags = rcNts != SQL_SUCCESS ? ReadDiags(SQL_HANDLE_ENV, envNts) : [];
            _ = SQLFreeHandle(SQL_HANDLE_ENV, envNts);
            envTests.Add(new { attr = "SQL_ATTR_OUTPUT_NTS=SQL_FALSE", rc = RcName(rcNts), diags = ntsDiags });

            steps.Add(new NativeProbeStep
            {
                Name = "SQLSetEnvAttr.versions-and-nts",
                Status = "OK",
                Data = ToJson(envTests),
            });
        }

        // Main env for remaining tests
        _ = AllocEnv(SQL_OV_ODBC3_80, out nint mainEnv);
        try
        {
            // 3. Connect variants: RW ACCDB, ReadOnly ACCDB + write refusal, RW MDB, Password (good/wrong/missing), Missing file, Bad driver
            {
                var connVariants = new List<object>();

                // RW ACCDB
                short rcRw = DriverConnect(mainEnv, $"{DriverPrefix}Dbq={accdbPath};", out nint dbcRw, out string outRw, out short outRwLen, out var diagRw);
                connVariants.Add(new { caseName = "rw-accdb", rc = RcName(rcRw), outLen = outRwLen, outConnStr = SanitizePath(outRw, attemptDir), diags = diagRw });

                // ReadOnly=1 ACCDB + INSERT refusal (NotModelled.OdbcReadOnlyMutation)
                short rcRo = DriverConnect(mainEnv, $"{DriverPrefix}Dbq={accdbPath};ReadOnly=1;", out nint dbcRo, out string outRo, out _, out var diagRo);
                object? roInsert = null;
                string roInfo = "";
                if (rcRo is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO)
                {
                    roInfo = GetInfoString(dbcRo, 25 /* SQL_DATA_SOURCE_READ_ONLY */, out _);
                    _ = SQLAllocHandle(SQL_HANDLE_STMT, dbcRo, out nint stRo);
                    short rcIns = ExecDirect(stRo, "INSERT INTO Seq (ID) VALUES (999)");
                    roInsert = new { rc = RcName(rcIns), diags = ReadDiags(SQL_HANDLE_STMT, stRo) };
                    _ = SQLFreeHandle(SQL_HANDLE_STMT, stRo);
                    DisconnectAndFree(dbcRo);
                }
                else if (dbcRo != 0) _ = SQLFreeHandle(SQL_HANDLE_DBC, dbcRo);
                connVariants.Add(new { caseName = "readonly-accdb", rc = RcName(rcRo), dataSourceReadOnly = roInfo, outConnStr = SanitizePath(outRo, attemptDir), insertAttempt = roInsert, diags = diagRo });

                // Password good / wrong / missing
                foreach ((string cname, string cstr) in new[]
                {
                    ("pwd-correct", $"{DriverPrefix}Dbq={pwdPath};Pwd=secret1;"),
                    ("pwd-wrong", $"{DriverPrefix}Dbq={pwdPath};Pwd=wrongpwd;"),
                    ("pwd-missing", $"{DriverPrefix}Dbq={pwdPath};"),
                    ("missing-file", $"{DriverPrefix}Dbq={Path.Combine(attemptDir, "work", "no-such-file.accdb")};"),
                    ("bad-driver", $"Driver={{NoSuchCalcDbDriver}};Dbq={accdbPath};"),
                })
                {
                    short rcC = DriverConnect(mainEnv, cstr, out nint dbcC, out string outC, out _, out var diagC);
                    connVariants.Add(new { caseName = cname, rc = RcName(rcC), outConnStr = SanitizePath(outC, attemptDir), diags = diagC });
                    if (rcC is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO) DisconnectAndFree(dbcC);
                    else if (dbcC != 0) _ = SQLFreeHandle(SQL_HANDLE_DBC, dbcC);
                }

                steps.Add(new NativeProbeStep
                {
                    Name = "SQLDriverConnectW.matrix",
                    Status = "OK",
                    Data = ToJson(connVariants),
                });

                // 4. Full SQLGetInfoW matrix on ACCDB and MDB
                short rcMdb = DriverConnect(mainEnv, $"{DriverPrefix}Dbq={mdbPath};", out nint dbcMdb, out _, out _, out _);
                var infoAccdb = CollectGetInfoMatrix(dbcRw, attemptDir);
                var infoMdb = rcMdb is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO ? CollectGetInfoMatrix(dbcMdb, attemptDir) : new Dictionary<string, object>();
                steps.Add(new NativeProbeStep
                {
                    Name = "SQLGetInfoW.matrix-accdb-mdb",
                    Status = "OK",
                    Data = ToJson(new { accdb = infoAccdb, mdb = infoMdb }),
                });

                // 5. SQLGetInfoW byte-unit truncation (01004)
                {
                    char* tiny = stackalloc char[4]; // 6 bytes passed = 2 chars + NUL
                    short rcTrunc = SQLGetInfoW(dbcRw, 6 /* SQL_DRIVER_NAME */, tiny, 6, out short neededBytes);
                    string truncStr = Marshal.PtrToStringUni((nint)tiny) ?? "";
                    var truncDiags = ReadDiags(SQL_HANDLE_DBC, dbcRw);
                    steps.Add(new NativeProbeStep
                    {
                        Name = "SQLGetInfoW.truncation-01004",
                        Status = RcName(rcTrunc),
                        ReturnCode = rcTrunc,
                        Detail = $"bufBytes=6, neededBytes={neededBytes}, value='{truncStr}'",
                        Data = ToJson(new { bufferBytes = 6, neededBytes, truncatedValue = truncStr, diags = truncDiags }),
                    });
                }

                // 6. SQLGetFunctions (SQL_API_ODBC3_ALL_FUNCTIONS)
                {
                    ushort[] bitmap = new ushort[250];
                    short rcFn;
                    fixed (ushort* pBmp = bitmap)
                    {
                        rcFn = SQLGetFunctions(dbcRw, SQL_API_ODBC3_ALL_FUNCTIONS, pBmp);
                    }
                    var supported = new List<int>();
                    if (rcFn is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO)
                    {
                        for (int id = 1; id < 250 * 16; id++)
                        {
                            if ((bitmap[id >> 4] & (1 << (id & 0xF))) != 0)
                            {
                                supported.Add(id);
                            }
                        }
                    }
                    steps.Add(new NativeProbeStep
                    {
                        Name = "SQLGetFunctions.odbc3-all",
                        Status = RcName(rcFn),
                        ReturnCode = rcFn,
                        Detail = $"supportedCount={supported.Count}",
                        Data = ToJson(new { supportedCount = supported.Count, supportedFunctionIds = supported }),
                    });
                }

                // 7. Connection attributes: TXN_ISOLATION, ASYNC_ENABLE, CURRENT_CATALOG
                {
                    var connAttrs = new List<object>();
                    foreach ((string name, int iso) in new[]
                    {
                        ("READ_UNCOMMITTED", 1),
                        ("READ_COMMITTED", 2),
                        ("REPEATABLE_READ", 4),
                        ("SERIALIZABLE", 8),
                    })
                    {
                        short rcIso = SQLSetConnectAttrW(dbcRw, SQL_ATTR_TXN_ISOLATION, (nint)iso, 0);
                        int curIso = 0;
                        _ = SQLGetConnectAttrW(dbcRw, SQL_ATTR_TXN_ISOLATION, &curIso, 4, out _);
                        connAttrs.Add(new { attr = "SQL_ATTR_TXN_ISOLATION", requested = name, requestedVal = iso, rc = RcName(rcIso), effectiveVal = curIso, diags = rcIso != SQL_SUCCESS ? ReadDiags(SQL_HANDLE_DBC, dbcRw) : [] });
                    }
                    short rcAsync = SQLSetConnectAttrW(dbcRw, SQL_ATTR_ASYNC_ENABLE, (nint)1, 0);
                    connAttrs.Add(new { attr = "SQL_ATTR_ASYNC_ENABLE=1", rc = RcName(rcAsync), diags = rcAsync != SQL_SUCCESS ? ReadDiags(SQL_HANDLE_DBC, dbcRw) : [] });

                    char* catBuf = stackalloc char[512];
                    short rcGetCat = SQLGetConnectAttrW(dbcRw, SQL_ATTR_CURRENT_CATALOG, catBuf, 1024, out int catBytes);
                    string curCat = rcGetCat is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO ? SanitizePath(new string(catBuf, 0, Math.Min(catBytes / 2, 511)), attemptDir) : "";
                    fixed (char* newCat = "NoSuchCatalog")
                    {
                        short rcSetCat = SQLSetConnectAttrW(dbcRw, SQL_ATTR_CURRENT_CATALOG, (nint)newCat, SQL_NTS);
                        connAttrs.Add(new { attr = "SQL_ATTR_CURRENT_CATALOG", current = curCat, setRc = RcName(rcSetCat), diags = rcSetCat != SQL_SUCCESS ? ReadDiags(SQL_HANDLE_DBC, dbcRw) : [] });
                    }
                    steps.Add(new NativeProbeStep
                    {
                        Name = "SQLSetConnectAttrW.isolation-async-catalog",
                        Status = "OK",
                        Data = ToJson(connAttrs),
                    });
                }

                // 8. SQLGetDiagFieldW / SQLGetDiagRecW on invalid SQL + handle lifetime (disconnect with active stmt & free while connected)
                {
                    _ = SQLAllocHandle(SQL_HANDLE_STMT, dbcRw, out nint stErr);
                    short rcBad = ExecDirect(stErr, "SELECT * FROM NoSuchTableXYZ");
                    int diagNum = 0;
                    short diagRet = 0;
                    long diagRow = 0;
                    int diagCol = 0;
                    int diagNative = 0;
                    char* stateBuf = stackalloc char[16];
                    char* msgBuf = stackalloc char[512];
                    _ = SQLGetDiagFieldW(SQL_HANDLE_STMT, stErr, 0, SQL_DIAG_NUMBER, &diagNum, 4, out _);
                    _ = SQLGetDiagFieldW(SQL_HANDLE_STMT, stErr, 0, SQL_DIAG_RETURNCODE, &diagRet, 2, out _);
                    _ = SQLGetDiagFieldW(SQL_HANDLE_STMT, stErr, 1, SQL_DIAG_SQLSTATE, stateBuf, 16, out _);
                    _ = SQLGetDiagFieldW(SQL_HANDLE_STMT, stErr, 1, SQL_DIAG_NATIVE, &diagNative, 4, out _);
                    _ = SQLGetDiagFieldW(SQL_HANDLE_STMT, stErr, 1, SQL_DIAG_ROW_NUMBER, &diagRow, 8, out _);
                    _ = SQLGetDiagFieldW(SQL_HANDLE_STMT, stErr, 1, SQL_DIAG_COLUMN_NUMBER, &diagCol, 4, out _);
                    _ = SQLGetDiagFieldW(SQL_HANDLE_STMT, stErr, 1, SQL_DIAG_MESSAGE_TEXT, msgBuf, 1024, out short msgBytes);
                    var diagRecs = ReadDiags(SQL_HANDLE_STMT, stErr);
                    _ = SQLFreeHandle(SQL_HANDLE_STMT, stErr);

                    // Active cursor + FreeHandle(DBC) while connected + Disconnect with active stmt
                    _ = SQLAllocHandle(SQL_HANDLE_STMT, dbcRw, out nint stActive);
                    short rcOpen = ExecDirect(stActive, "SELECT ID FROM Items");
                    short rcFetch1 = SQLFetch(stActive);
                    short rcFreeWhileConn = SQLFreeHandle(SQL_HANDLE_DBC, dbcRw);
                    var freeWhileConnDiags = ReadDiags(SQL_HANDLE_DBC, dbcRw);
                    short rcDiscActive = SQLDisconnect(dbcRw);
                    var discActiveDiags = rcDiscActive != SQL_SUCCESS ? ReadDiags(SQL_HANDLE_DBC, dbcRw) : [];
                    _ = SQLFreeHandle(SQL_HANDLE_DBC, dbcRw);
                    dbcRw = 0;

                    steps.Add(new NativeProbeStep
                    {
                        Name = "SQLGetDiagFieldW.and-handle-lifetime",
                        Status = "OK",
                        Data = ToJson(new
                        {
                            invalidSql = new
                            {
                                rc = RcName(rcBad),
                                diagNumber = diagNum,
                                diagReturnCode = diagRet,
                                diagSqlState = Marshal.PtrToStringUni((nint)stateBuf),
                                diagNative,
                                diagRowNumber = diagRow,
                                diagColumnNumber = diagCol,
                                diagMessageBytes = msgBytes,
                                diagMessage = Marshal.PtrToStringUni((nint)msgBuf),
                                diagRecs,
                            },
                            activeCursorLifetime = new
                            {
                                execRc = RcName(rcOpen),
                                fetch1Rc = RcName(rcFetch1),
                                freeDbcWhileConnectedRc = RcName(rcFreeWhileConn),
                                freeDbcWhileConnectedDiags = freeWhileConnDiags,
                                disconnectWithActiveStmtRc = RcName(rcDiscActive),
                                disconnectWithActiveStmtDiags = discActiveDiags,
                            },
                        }),
                    });
                }

                if (dbcMdb != 0) DisconnectAndFree(dbcMdb);
                if (dbcRw != 0) DisconnectAndFree(dbcRw);
            }
        }
        finally
        {
            _ = SQLFreeHandle(SQL_HANDLE_ENV, mainEnv);
        }
    }

    private static Dictionary<string, object> CollectGetInfoMatrix(nint dbc, string attemptDir)
    {
        var map = new Dictionary<string, object>(StringComparer.Ordinal);
        (string Name, ushort Id, string Kind)[] items =
        [
            ("SQL_DATA_SOURCE_NAME", 2, "str"),
            ("SQL_DRIVER_NAME", 6, "str"),
            ("SQL_DRIVER_VER", 7, "str"),
            ("SQL_ODBC_VER", 10, "str"),
            ("SQL_SEARCH_PATTERN_ESCAPE", 14, "str"),
            ("SQL_DATABASE_NAME", 16, "path"),
            ("SQL_DBMS_NAME", 17, "str"),
            ("SQL_DBMS_VER", 18, "str"),
            ("SQL_CONCAT_NULL_BEHAVIOR", 22, "u16"),
            ("SQL_CURSOR_COMMIT_BEHAVIOR", 23, "u16"),
            ("SQL_CURSOR_ROLLBACK_BEHAVIOR", 24, "u16"),
            ("SQL_DATA_SOURCE_READ_ONLY", 25, "str"),
            ("SQL_DEFAULT_TXN_ISOLATION", 26, "u32"),
            ("SQL_IDENTIFIER_CASE", 28, "u16"),
            ("SQL_IDENTIFIER_QUOTE_CHAR", 29, "str"),
            ("SQL_MAX_COLUMN_NAME_LEN", 30, "u16"),
            ("SQL_MAX_SCHEMA_NAME_LEN", 32, "u16"),
            ("SQL_MAX_PROCEDURE_NAME_LEN", 33, "u16"),
            ("SQL_MAX_CATALOG_NAME_LEN", 34, "u16"),
            ("SQL_MAX_TABLE_NAME_LEN", 35, "u16"),
            ("SQL_SCHEMA_TERM", 39, "str"),
            ("SQL_CATALOG_NAME_SEPARATOR", 41, "str"),
            ("SQL_CATALOG_TERM", 42, "str"),
            ("SQL_SCROLL_OPTIONS", 44, "u32"),
            ("SQL_TABLE_TERM", 45, "str"),
            ("SQL_TXN_CAPABLE", 46, "u16"),
            ("SQL_TXN_ISOLATION_OPTION", 72, "u32"),
            ("SQL_DRIVER_ODBC_VER", 77, "str"),
            ("SQL_GETDATA_EXTENSIONS", 81, "u32"),
            ("SQL_BOOKMARK_PERSISTENCE", 82, "u32"),
            ("SQL_NULL_COLLATION", 85, "u16"),
            ("SQL_QUOTED_IDENTIFIER_CASE", 93, "u16"),
            ("SQL_DYNAMIC_CURSOR_ATTRIBUTES1", 144, "u32"),
            ("SQL_FORWARD_ONLY_CURSOR_ATTRIBUTES1", 146, "u32"),
            ("SQL_KEYSET_CURSOR_ATTRIBUTES1", 150, "u32"),
            ("SQL_PARAM_ARRAY_ROW_COUNTS", 153, "u32"),
            ("SQL_PARAM_ARRAY_SELECTS", 154, "u32"),
            ("SQL_STATIC_CURSOR_ATTRIBUTES1", 167, "u32"),
            ("SQL_MAX_IDENTIFIER_LEN", 10005, "u16"),
            ("SQL_ASYNC_MODE", 10021, "u32"),
            ("UNSUPPORTED_9999", 9999, "u32"),
        ];

        foreach ((string name, ushort id, string kind) in items)
        {
            if (kind is "str" or "path")
            {
                string val = GetInfoString(dbc, id, out short rc);
                if (kind == "path") val = SanitizePath(val, attemptDir);
                map[name] = rc is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO
                    ? new { rc = RcName(rc), value = val }
                    : new { rc = RcName(rc), diags = ReadDiags(SQL_HANDLE_DBC, dbc) };
            }
            else if (kind == "u16")
            {
                ushort v = 0;
                short rc = SQLGetInfoW(dbc, id, &v, 2, out short len);
                map[name] = rc is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO
                    ? new { rc = RcName(rc), value = v, bytes = len }
                    : new { rc = RcName(rc), diags = ReadDiags(SQL_HANDLE_DBC, dbc) };
            }
            else
            {
                uint v = 0;
                short rc = SQLGetInfoW(dbc, id, &v, 4, out short len);
                map[name] = rc is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO
                    ? new { rc = RcName(rc), value = v, hex = $"0x{v:X8}", bytes = len }
                    : new { rc = RcName(rc), diags = ReadDiags(SQL_HANDLE_DBC, dbc) };
            }
        }
        return map;
    }

    private static string GetInfoString(nint dbc, ushort infoType, out short rc)
    {
        char* buf = stackalloc char[512];
        rc = SQLGetInfoW(dbc, infoType, buf, 1024, out short bytes);
        if (rc is not (SQL_SUCCESS or SQL_SUCCESS_WITH_INFO)) return "";
        return Marshal.PtrToStringUni((nint)buf) ?? "";
    }

    // --- Scenario 2: ODBC-ABI, ODBC-DESC, and every statement attribute ---
    private static void RunAbiDescStmtAttrs(List<NativeProbeStep> steps, string accdbPath)
    {
        _ = AllocEnv(SQL_OV_ODBC3_80, out nint env);
        short rcConn = DriverConnect(env, $"{DriverPrefix}Dbq={accdbPath};", out nint dbc, out _, out _, out _);
        try
        {
            // 1. Guarded x64 SQLLEN/SQLULEN (8-byte) and SQLUSMALLINT (2-byte) ABI check
            {
                _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint st);
                const ulong Canary64 = 0xDEADBEEFCAFEBABEul;
                const ushort Canary16 = 0xBEEF;
                ulong* rowsFetchedBuf = stackalloc ulong[3];
                rowsFetchedBuf[0] = Canary64;
                rowsFetchedBuf[1] = 0x1122334455667788ul;
                rowsFetchedBuf[2] = Canary64;

                ushort* statusBuf = stackalloc ushort[5];
                statusBuf[0] = Canary16;
                statusBuf[1] = 0xAAAA;
                statusBuf[2] = 0xAAAA;
                statusBuf[3] = 0xAAAA;
                statusBuf[4] = Canary16;

                long* indBuf = stackalloc long[5];
                for (int i = 0; i < 5; i++) indBuf[i] = unchecked((long)Canary64);
                int* idVals = stackalloc int[3];

                _ = SQLSetStmtAttrW(st, SQL_ATTR_ROW_ARRAY_SIZE, (nint)3, 0);
                _ = SQLSetStmtAttrW(st, SQL_ATTR_ROWS_FETCHED_PTR, (nint)(rowsFetchedBuf + 1), 0);
                _ = SQLSetStmtAttrW(st, SQL_ATTR_ROW_STATUS_PTR, (nint)(statusBuf + 1), 0);
                short rcExec = ExecDirect(st, "SELECT ID FROM Items ORDER BY ID");
                short rcBind = SQLBindCol(st, 1, SQL_C_SLONG, idVals, 4, indBuf + 1);
                short rcFetch = SQLFetch(st);
                steps.Add(new NativeProbeStep
                {
                    Name = "ABI.guarded-x64-sqllen-sqlulen-status",
                    Status = RcName(rcFetch),
                    ReturnCode = rcFetch,
                    Data = ToJson(new
                    {
                        execRc = RcName(rcExec),
                        bindRc = RcName(rcBind),
                        rowsFetched = rowsFetchedBuf[1],
                        rowsFetchedCanaryBeforeIntact = rowsFetchedBuf[0] == Canary64,
                        rowsFetchedCanaryAfterIntact = rowsFetchedBuf[2] == Canary64,
                        rowStatus = new[] { statusBuf[1], statusBuf[2], statusBuf[3] },
                        statusCanaryBeforeIntact = statusBuf[0] == Canary16,
                        statusCanaryAfterIntact = statusBuf[4] == Canary16,
                        indValues = new[] { indBuf[1], indBuf[2], indBuf[3] },
                        indCanaryBeforeIntact = (ulong)indBuf[0] == Canary64,
                        indCanaryAfterIntact = (ulong)indBuf[4] == Canary64,
                        ids = new[] { idVals[0], idVals[1], idVals[2] },
                    }),
                });
                _ = SQLFreeHandle(SQL_HANDLE_STMT, st);
            }

            // 2. Descriptors: ARD/APD/IRD/IPD, SQLGetDescFieldW, SQLGetDescRecW, SQLDescribeColW, SQLSetDescFieldW, SQLCopyDesc
            {
                _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint st);
                nint ard = 0, apd = 0, ird = 0, ipd = 0;
                short rcArd = SQLGetStmtAttrW(st, SQL_ATTR_APP_ROW_DESC, &ard, 0, out _);
                short rcApd = SQLGetStmtAttrW(st, SQL_ATTR_APP_PARAM_DESC, &apd, 0, out _);
                short rcIrd = SQLGetStmtAttrW(st, SQL_ATTR_IMP_ROW_DESC, &ird, 0, out _);
                short rcIpd = SQLGetStmtAttrW(st, SQL_ATTR_IMP_PARAM_DESC, &ipd, 0, out _);

                short rcExec = ExecDirect(st, "SELECT ID, Code, L, D, C, Dt, Txt, M, B, Bin, Y, Sh, Bt, Sg, G, N FROM Items ORDER BY ID");
                short numCols = 0;
                _ = SQLNumResultCols(st, out numCols);
                short irdCount = 0;
                short rcIrdCount = SQLGetDescFieldW(ird, 0, SQL_DESC_COUNT, &irdCount, 2, out _);

                var cols = new List<object>();
                char* nameBuf = stackalloc char[128];
                char* typeNameBuf = stackalloc char[128];
                char* baseColBuf = stackalloc char[128];
                char* baseTblBuf = stackalloc char[128];
                for (short c = 1; c <= numCols; c++)
                {
                    short rcDC = SQLDescribeColW(st, (ushort)c, nameBuf, 128, out short nameLen, out short sqlType, out ulong colSize, out short decDigits, out short nullable);
                    string colName = new(nameBuf, 0, Math.Min(nameLen, (short)127));
                    short descType = 0, conciseType = 0, descScale = 0, descPrec = 0, descNull = 0, descUnsigned = 0, descUpd = 0, descAuto = 0;
                    ulong descLen = 0;
                    long descOctet = 0;
                    _ = SQLGetDescFieldW(ird, c, SQL_DESC_TYPE, &descType, 2, out _);
                    _ = SQLGetDescFieldW(ird, c, SQL_DESC_CONCISE_TYPE, &conciseType, 2, out _);
                    _ = SQLGetDescFieldW(ird, c, SQL_DESC_LENGTH, &descLen, 8, out _);
                    _ = SQLGetDescFieldW(ird, c, SQL_DESC_OCTET_LENGTH, &descOctet, 8, out _);
                    _ = SQLGetDescFieldW(ird, c, SQL_DESC_PRECISION, &descPrec, 2, out _);
                    _ = SQLGetDescFieldW(ird, c, SQL_DESC_SCALE, &descScale, 2, out _);
                    _ = SQLGetDescFieldW(ird, c, SQL_DESC_NULLABLE, &descNull, 2, out _);
                    _ = SQLGetDescFieldW(ird, c, SQL_DESC_UNSIGNED, &descUnsigned, 2, out _);
                    _ = SQLGetDescFieldW(ird, c, SQL_DESC_UPDATABLE, &descUpd, 2, out _);
                    _ = SQLGetDescFieldW(ird, c, SQL_DESC_AUTO_UNIQUE_VALUE, &descAuto, 2, out _);
                    typeNameBuf[0] = '\0';
                    baseColBuf[0] = '\0';
                    baseTblBuf[0] = '\0';
                    _ = SQLGetDescFieldW(ird, c, SQL_DESC_TYPE_NAME, typeNameBuf, 256, out _);
                    _ = SQLGetDescFieldW(ird, c, SQL_DESC_BASE_COLUMN_NAME, baseColBuf, 256, out _);
                    _ = SQLGetDescFieldW(ird, c, SQL_DESC_BASE_TABLE_NAME, baseTblBuf, 256, out _);

                    short recType = 0, recSubType = 0, recPrec = 0, recScale = 0, recNull = 0;
                    long recLen = 0;
                    short rcRec = SQLGetDescRecW(ird, c, nameBuf, 128, out _, out recType, out recSubType, out recLen, out recPrec, out recScale, out recNull);

                    cols.Add(new
                    {
                        ordinal = c,
                        name = colName,
                        describeCol = new { rc = RcName(rcDC), sqlType, colSize, decDigits, nullable },
                        irdFields = new
                        {
                            type = descType,
                            conciseType,
                            length = descLen,
                            octetLength = descOctet,
                            precision = descPrec,
                            scale = descScale,
                            nullable = descNull,
                            unsigned = descUnsigned,
                            updatable = descUpd,
                            autoUnique = descAuto,
                            typeName = Marshal.PtrToStringUni((nint)typeNameBuf),
                            baseColumn = Marshal.PtrToStringUni((nint)baseColBuf),
                            baseTable = Marshal.PtrToStringUni((nint)baseTblBuf),
                        },
                        descRec = new { rc = RcName(rcRec), type = recType, subType = recSubType, length = recLen, precision = recPrec, scale = recScale, nullable = recNull },
                    });
                }

                // Test SQLSetDescFieldW on ARD and SQLCopyDesc
                int boundId = 0;
                long boundInd = 0;
                short rcSetType = SQLSetDescFieldW(ard, 1, SQL_DESC_CONCISE_TYPE, (nint)SQL_C_SLONG, 0);
                short rcSetInd = SQLSetDescFieldW(ard, 1, SQL_DESC_INDICATOR_PTR, (nint)(&boundInd), 0);
                short rcSetOct = SQLSetDescFieldW(ard, 1, SQL_DESC_OCTET_LENGTH_PTR, (nint)(&boundInd), 0);
                short rcSetData = SQLSetDescFieldW(ard, 1, SQL_DESC_DATA_PTR, (nint)(&boundId), 0);
                short rcFetchViaDesc = SQLFetch(st);

                _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint st2);
                nint ard2 = 0;
                _ = SQLGetStmtAttrW(st2, SQL_ATTR_APP_ROW_DESC, &ard2, 0, out _);
                short rcCopyArd = SQLCopyDesc(ard, ard2);
                short rcCopyIrdToArd = SQLCopyDesc(ird, ard2);
                var copyIrdDiags = rcCopyIrdToArd != SQL_SUCCESS ? ReadDiags(SQL_HANDLE_DESC, ard2) : [];

                steps.Add(new NativeProbeStep
                {
                    Name = "Descriptors.ARD-APD-IRD-IPD-and-CopyDesc",
                    Status = "OK",
                    Data = ToJson(new
                    {
                        handles = new { ard = ard != 0, apd = apd != 0, ird = ird != 0, ipd = ipd != 0, rcArd = RcName(rcArd), rcApd = RcName(rcApd), rcIrd = RcName(rcIrd), rcIpd = RcName(rcIpd) },
                        execRc = RcName(rcExec),
                        numCols,
                        irdCount,
                        rcIrdCount = RcName(rcIrdCount),
                        columns = cols,
                        ardBindViaSetDescField = new
                        {
                            rcSetType = RcName(rcSetType),
                            rcSetInd = RcName(rcSetInd),
                            rcSetOct = RcName(rcSetOct),
                            rcSetData = RcName(rcSetData),
                            rcFetch = RcName(rcFetchViaDesc),
                            fetchedId = boundId,
                            fetchedInd = boundInd,
                        },
                        copyDesc = new
                        {
                            ardToArd2Rc = RcName(rcCopyArd),
                            irdToArd2Rc = RcName(rcCopyIrdToArd),
                            irdToArd2Diags = copyIrdDiags,
                        },
                    }),
                });
                _ = SQLFreeHandle(SQL_HANDLE_STMT, st2);
                _ = SQLFreeHandle(SQL_HANDLE_STMT, st);
            }

            // 3. Complete Statement Attributes Matrix (settling all 10+ NotModelled.OdbcStmtAttr*!)
            {
                var attrMatrix = new List<object>();
                (string AttrName, int AttrId, (string Label, long Value)[] Values)[] tests =
                [
                    ("SQL_ATTR_CURSOR_TYPE", SQL_ATTR_CURSOR_TYPE, [("FORWARD_ONLY", 0), ("KEYSET_DRIVEN", 1), ("DYNAMIC", 2), ("STATIC", 3)]),
                    ("SQL_ATTR_CURSOR_SCROLLABLE", SQL_ATTR_CURSOR_SCROLLABLE, [("NONSCROLLABLE", 0), ("SCROLLABLE", 1)]),
                    ("SQL_ATTR_CURSOR_SENSITIVITY", SQL_ATTR_CURSOR_SENSITIVITY, [("UNSPECIFIED", 0), ("INSENSITIVE", 1), ("SENSITIVE", 2)]),
                    ("SQL_ATTR_CONCURRENCY", SQL_ATTR_CONCURRENCY, [("READ_ONLY", 1), ("LOCK", 2), ("ROWVER", 3), ("VALUES", 4)]),
                    ("SQL_ATTR_MAX_ROWS", SQL_ATTR_MAX_ROWS, [("0", 0), ("2", 2)]),
                    ("SQL_ATTR_MAX_LENGTH", SQL_ATTR_MAX_LENGTH, [("0", 0), ("4", 4)]),
                    ("SQL_ATTR_NOSCAN", SQL_ATTR_NOSCAN, [("OFF", 0), ("ON", 1)]),
                    ("SQL_ATTR_QUERY_TIMEOUT", SQL_ATTR_QUERY_TIMEOUT, [("0", 0), ("5", 5), ("30", 30)]),
                    ("SQL_ATTR_USE_BOOKMARKS", SQL_ATTR_USE_BOOKMARKS, [("OFF", 0), ("FIXED", 1), ("VARIABLE", 2)]),
                    ("SQL_ATTR_ENABLE_AUTO_IPD", SQL_ATTR_ENABLE_AUTO_IPD, [("OFF", 0), ("ON", 1)]),
                    ("SQL_ATTR_ASYNC_ENABLE", SQL_ATTR_ASYNC_ENABLE, [("OFF", 0), ("ON", 1)]),
                    ("SQL_ATTR_METADATA_ID", SQL_ATTR_METADATA_ID, [("FALSE", 0), ("TRUE", 1)]),
                    ("SQL_ATTR_KEYSET_SIZE", SQL_ATTR_KEYSET_SIZE, [("0", 0), ("10", 10)]),
                    ("SQL_ATTR_SIMULATE_CURSOR", SQL_ATTR_SIMULATE_CURSOR, [("NON_UNIQUE", 0), ("TRY_UNIQUE", 1), ("UNIQUE", 2)]),
                ];

                foreach ((string attrName, int attrId, var values) in tests)
                {
                    var cases = new List<object>();
                    foreach ((string label, long val) in values)
                    {
                        _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint st);
                        long defaultVal = -999;
                        short rcDef = SQLGetStmtAttrW(st, attrId, &defaultVal, 0, out _);
                        short rcSet = SQLSetStmtAttrW(st, attrId, (nint)val, 0);
                        var diags = rcSet != SQL_SUCCESS ? ReadDiags(SQL_HANDLE_STMT, st) : [];
                        long afterVal = -999;
                        short rcAfter = SQLGetStmtAttrW(st, attrId, &afterVal, 0, out _);
                        cases.Add(new { label, requested = val, defaultRc = RcName(rcDef), defaultVal, setRc = RcName(rcSet), afterRc = RcName(rcAfter), effectiveVal = afterVal, diags });
                        _ = SQLFreeHandle(SQL_HANDLE_STMT, st);
                    }
                    attrMatrix.Add(new { attribute = attrName, attrId, cases });
                }

                // Functional checks for MAX_ROWS=2, MAX_LENGTH=4, NOSCAN=ON/OFF, AUTO_IPD=ON, FETCH_BOOKMARK_PTR
                var functional = new List<object>();
                {
                    // MAX_ROWS=2
                    _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint st);
                    _ = SQLSetStmtAttrW(st, SQL_ATTR_MAX_ROWS, (nint)2, 0);
                    short rcE = ExecDirect(st, "SELECT ID FROM Seq ORDER BY ID");
                    int count = 0;
                    while (SQLFetch(st) is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO) count++;
                    functional.Add(new { check = "MAX_ROWS=2-on-Seq(32)", execRc = RcName(rcE), fetchedRows = count });
                    _ = SQLFreeHandle(SQL_HANDLE_STMT, st);
                }
                {
                    // MAX_LENGTH=4 on Txt
                    _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint st);
                    _ = SQLSetStmtAttrW(st, SQL_ATTR_MAX_LENGTH, (nint)4, 0);
                    _ = ExecDirect(st, "SELECT Txt FROM Items WHERE ID = 1");
                    short rcF = SQLFetch(st);
                    char* buf = stackalloc char[128];
                    short rcG = SQLGetData(st, 1, SQL_C_WCHAR, buf, 256, out long ind);
                    functional.Add(new { check = "MAX_LENGTH=4-on-Items.Txt", fetchRc = RcName(rcF), getDataRc = RcName(rcG), ind, text = Marshal.PtrToStringUni((nint)buf) });
                    _ = SQLFreeHandle(SQL_HANDLE_STMT, st);
                }
                {
                    // NOSCAN=OFF vs ON on {fn UCASE('abc')}
                    char* buf = stackalloc char[32];
                    foreach (int noscan in new[] { 0, 1 })
                    {
                        _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint st);
                        short rcSet = SQLSetStmtAttrW(st, SQL_ATTR_NOSCAN, (nint)noscan, 0);
                        short rcE = ExecDirect(st, "SELECT {fn UCASE('abc')} FROM Items WHERE ID = 1");
                        string val = "";
                        if (rcE is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO && SQLFetch(st) is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO)
                        {
                            _ = SQLGetData(st, 1, SQL_C_WCHAR, buf, 64, out _);
                            val = Marshal.PtrToStringUni((nint)buf) ?? "";
                        }
                        functional.Add(new { check = $"NOSCAN={noscan}-escape-fn", setRc = RcName(rcSet), execRc = RcName(rcE), value = val, diags = rcE != SQL_SUCCESS ? ReadDiags(SQL_HANDLE_STMT, st) : [] });
                        _ = SQLFreeHandle(SQL_HANDLE_STMT, st);
                    }
                }
                {
                    // AUTO_IPD=ON + SQLPrepareW
                    _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint st);
                    short rcAuto = SQLSetStmtAttrW(st, SQL_ATTR_ENABLE_AUTO_IPD, (nint)1, 0);
                    short rcPrep = Prepare(st, "SELECT ID FROM Items WHERE Code = ?");
                    nint ipd = 0;
                    _ = SQLGetStmtAttrW(st, SQL_ATTR_IMP_PARAM_DESC, &ipd, 0, out _);
                    short ipdCount = -1;
                    short rcCnt = SQLGetDescFieldW(ipd, 0, SQL_DESC_COUNT, &ipdCount, 2, out _);
                    functional.Add(new { check = "AUTO_IPD=ON-after-Prepare", setRc = RcName(rcAuto), prepRc = RcName(rcPrep), ipdCountRc = RcName(rcCnt), ipdCount });
                    _ = SQLFreeHandle(SQL_HANDLE_STMT, st);
                }
                {
                    // SQL_ATTR_FETCH_BOOKMARK_PTR
                    _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint st);
                    byte* bmk = stackalloc byte[16];
                    short rcPtr = SQLSetStmtAttrW(st, SQL_ATTR_FETCH_BOOKMARK_PTR, (nint)bmk, 0);
                    nint back = 0;
                    short rcGet = SQLGetStmtAttrW(st, SQL_ATTR_FETCH_BOOKMARK_PTR, &back, 0, out _);
                    functional.Add(new { check = "FETCH_BOOKMARK_PTR", setRc = RcName(rcPtr), getRc = RcName(rcGet), roundTripMatch = back == (nint)bmk, diags = rcPtr != SQL_SUCCESS ? ReadDiags(SQL_HANDLE_STMT, st) : [] });
                    _ = SQLFreeHandle(SQL_HANDLE_STMT, st);
                }

                steps.Add(new NativeProbeStep
                {
                    Name = "SQLSetStmtAttrW.full-matrix-and-functional",
                    Status = "OK",
                    Data = ToJson(new { attrMatrix, functional }),
                });
            }
        }
        finally
        {
            if (rcConn is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO) DisconnectAndFree(dbc);
            else if (dbc != 0) _ = SQLFreeHandle(SQL_HANDLE_DBC, dbc);
            _ = SQLFreeHandle(SQL_HANDLE_ENV, env);
        }
    }

    // --- Scenario 3: ODBC-FETCH, ODBC-ARRAY, ODBC-GETDATA, ODBC-NEEDDATA ---
    private static void RunFetchArrayGetDataNeedData(List<NativeProbeStep> steps, string accdbPath)
    {
        _ = AllocEnv(SQL_OV_ODBC3_80, out nint env);
        short rcConn = DriverConnect(env, $"{DriverPrefix}Dbq={accdbPath};", out nint dbc, out _, out _, out _);
        try
        {
            // 1. SQLBindCol + SQLFetch on Items
            {
                _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint st);
                _ = ExecDirect(st, "SELECT ID, Code, Txt, L, C, Y FROM Items ORDER BY ID");
                int id = 0, l = 0;
                char* codeBuf = stackalloc char[32];
                char* txtBuf = stackalloc char[128];
                char* cBuf = stackalloc char[64];
                char* yBuf = stackalloc char[16];
                long idInd = 0, codeInd = 0, txtInd = 0, lInd = 0, cInd = 0, yInd = 0;
                _ = SQLBindCol(st, 1, SQL_C_SLONG, &id, 4, &idInd);
                _ = SQLBindCol(st, 2, SQL_C_WCHAR, codeBuf, 64, &codeInd);
                _ = SQLBindCol(st, 3, SQL_C_WCHAR, txtBuf, 256, &txtInd);
                _ = SQLBindCol(st, 4, SQL_C_SLONG, &l, 4, &lInd);
                _ = SQLBindCol(st, 5, SQL_C_WCHAR, cBuf, 128, &cInd);
                _ = SQLBindCol(st, 6, SQL_C_WCHAR, yBuf, 32, &yInd);
                var rows = new List<object>();
                while (true)
                {
                    short rcF = SQLFetch(st);
                    if (rcF == SQL_NO_DATA) break;
                    rows.Add(new
                    {
                        rc = RcName(rcF),
                        id = idInd == SQL_NULL_DATA ? (int?)null : id,
                        code = codeInd == SQL_NULL_DATA ? null : Marshal.PtrToStringUni((nint)codeBuf),
                        codeInd,
                        txt = txtInd == SQL_NULL_DATA ? null : Marshal.PtrToStringUni((nint)txtBuf),
                        txtInd,
                        l = lInd == SQL_NULL_DATA ? (int?)null : l,
                        c = cInd == SQL_NULL_DATA ? null : Marshal.PtrToStringUni((nint)cBuf),
                        y = yInd == SQL_NULL_DATA ? null : Marshal.PtrToStringUni((nint)yBuf),
                    });
                }
                steps.Add(new NativeProbeStep { Name = "SQLBindCol.SQLFetch-Items", Status = "OK", Detail = $"rows={rows.Count}", Data = ToJson(rows) });
                _ = SQLFreeHandle(SQL_HANDLE_STMT, st);
            }

            // 2. SQLFetchScroll (NEXT/PRIOR/FIRST/LAST/ABSOLUTE/RELATIVE) + Bookmarks on Seq
            {
                _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint st);
                short rcCur = SQLSetStmtAttrW(st, SQL_ATTR_CURSOR_TYPE, (nint)3 /* SQL_CURSOR_STATIC */, 0);
                short rcUb = SQLSetStmtAttrW(st, SQL_ATTR_USE_BOOKMARKS, (nint)2 /* SQL_UB_VARIABLE */, 0);
                short rcE = ExecDirect(st, "SELECT ID FROM Seq ORDER BY ID");
                int id = 0;
                long idInd = 0;
                byte* bmkBuf = stackalloc byte[32];
                long bmkInd = 0;
                short rcBindBmk = SQLBindCol(st, 0, SQL_C_VARBOOKMARK, bmkBuf, 32, &bmkInd);
                _ = SQLBindCol(st, 1, SQL_C_SLONG, &id, 4, &idInd);

                var nav = new List<object>();
                byte[]? savedBmk5 = null;
                (string Label, short Orient, long Offset)[] moves =
                [
                    ("FIRST", SQL_FETCH_FIRST, 0),
                    ("NEXT", SQL_FETCH_NEXT, 0),
                    ("LAST", SQL_FETCH_LAST, 0),
                    ("PRIOR", SQL_FETCH_PRIOR, 0),
                    ("ABS(5)", SQL_FETCH_ABSOLUTE, 5),
                    ("ABS(-1)", SQL_FETCH_ABSOLUTE, -1),
                    ("REL(-3)", SQL_FETCH_RELATIVE, -3),
                    ("REL(2)", SQL_FETCH_RELATIVE, 2),
                ];
                foreach ((string label, short orient, long off) in moves)
                {
                    short rcS = SQLFetchScroll(st, orient, off);
                    string bmkHex = rcS is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO && bmkInd > 0 && bmkInd <= 32
                        ? Convert.ToHexStringLower(new ReadOnlySpan<byte>(bmkBuf, (int)bmkInd))
                        : "";
                    if (label == "ABS(5)" && bmkHex.Length > 0)
                    {
                        savedBmk5 = new ReadOnlySpan<byte>(bmkBuf, (int)bmkInd).ToArray();
                    }
                    nav.Add(new { move = label, rc = RcName(rcS), id, bmkInd, bmkHex, diags = rcS != SQL_SUCCESS ? ReadDiags(SQL_HANDLE_STMT, st) : [] });
                }

                // Fetch by bookmark (back to row 5)
                object? bmkFetch = null;
                if (savedBmk5 is not null)
                {
                    fixed (byte* pSaved = savedBmk5)
                    {
                        short rcPtr = SQLSetStmtAttrW(st, SQL_ATTR_FETCH_BOOKMARK_PTR, (nint)pSaved, 0);
                        short rcFb = SQLFetchScroll(st, SQL_FETCH_BOOKMARK, 0);
                        short rcFbRel = SQLFetchScroll(st, SQL_FETCH_BOOKMARK, 2);
                        bmkFetch = new
                        {
                            setPtrRc = RcName(rcPtr),
                            fetchExactRc = RcName(rcFb),
                            fetchExactId = id,
                            fetchPlus2Rc = RcName(rcFbRel),
                            fetchPlus2Id = id,
                            diags = rcFb != SQL_SUCCESS ? ReadDiags(SQL_HANDLE_STMT, st) : [],
                        };
                    }
                }
                steps.Add(new NativeProbeStep
                {
                    Name = "SQLFetchScroll.and-bookmarks",
                    Status = "OK",
                    Data = ToJson(new { setCursorStaticRc = RcName(rcCur), setUseBookmarksRc = RcName(rcUb), bindCol0Rc = RcName(rcBindBmk), execRc = RcName(rcE), moves = nav, bookmarkFetch = bmkFetch }),
                });
                _ = SQLFreeHandle(SQL_HANDLE_STMT, st);
            }

            // 3. Column-wise & Row-wise fetch arrays + bind offset + partial final batch on Seq (32 rows)
            {
                // Column-wise (10 rows per batch -> 10, 10, 10, 2, NO_DATA)
                var colBatches = new List<object>();
                _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint stCol);
                _ = SQLSetStmtAttrW(stCol, SQL_ATTR_CURSOR_TYPE, (nint)3, 0);
                _ = SQLSetStmtAttrW(stCol, SQL_ATTR_ROW_BIND_TYPE, 0, 0);
                _ = SQLSetStmtAttrW(stCol, SQL_ATTR_ROW_ARRAY_SIZE, (nint)10, 0);
                ulong fetched = 0;
                ushort* statusArr = stackalloc ushort[10];
                int* idArr = stackalloc int[10];
                long* indArr = stackalloc long[10];
                _ = SQLSetStmtAttrW(stCol, SQL_ATTR_ROWS_FETCHED_PTR, (nint)(&fetched), 0);
                _ = SQLSetStmtAttrW(stCol, SQL_ATTR_ROW_STATUS_PTR, (nint)statusArr, 0);
                _ = ExecDirect(stCol, "SELECT ID FROM Seq ORDER BY ID");
                _ = SQLBindCol(stCol, 1, SQL_C_SLONG, idArr, 4, indArr);
                while (true)
                {
                    for (int i = 0; i < 10; i++) statusArr[i] = 99;
                    fetched = 0;
                    short rcF = SQLFetchScroll(stCol, SQL_FETCH_NEXT, 0);
                    if (rcF == SQL_NO_DATA)
                    {
                        colBatches.Add(new { rc = RcName(rcF), fetched });
                        break;
                    }
                    int n = (int)Math.Min(fetched, 10ul);
                    colBatches.Add(new
                    {
                        rc = RcName(rcF),
                        fetched,
                        ids = new ReadOnlySpan<int>(idArr, n).ToArray(),
                        statuses = new ReadOnlySpan<ushort>(statusArr, 10).ToArray(),
                    });
                }
                _ = SQLFreeHandle(SQL_HANDLE_STMT, stCol);

                // Row-wise with SQL_ATTR_ROW_BIND_OFFSET_PTR
                _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint stRow);
                _ = SQLSetStmtAttrW(stRow, SQL_ATTR_CURSOR_TYPE, (nint)3, 0);
                const int RowStride = 16; // 4-byte int + 4-byte pad + 8-byte SQLLEN
                _ = SQLSetStmtAttrW(stRow, SQL_ATTR_ROW_BIND_TYPE, (nint)RowStride, 0);
                _ = SQLSetStmtAttrW(stRow, SQL_ATTR_ROW_ARRAY_SIZE, (nint)4, 0);
                byte* rawBuf = stackalloc byte[RowStride * 8]; // slots 0..3 and shifted slots 4..7
                long bindOffset = 0;
                _ = SQLSetStmtAttrW(stRow, SQL_ATTR_ROW_BIND_OFFSET_PTR, (nint)(&bindOffset), 0);
                _ = SQLSetStmtAttrW(stRow, SQL_ATTR_ROWS_FETCHED_PTR, (nint)(&fetched), 0);
                _ = SQLSetStmtAttrW(stRow, SQL_ATTR_ROW_STATUS_PTR, (nint)statusArr, 0);
                _ = ExecDirect(stRow, "SELECT ID FROM Seq ORDER BY ID");
                _ = SQLBindCol(stRow, 1, SQL_C_SLONG, rawBuf, 4, (long*)(rawBuf + 8));
                short rcR1 = SQLFetchScroll(stRow, SQL_FETCH_NEXT, 0);
                int[] batch1 = [*(int*)(rawBuf + 0), *(int*)(rawBuf + 16), *(int*)(rawBuf + 32), *(int*)(rawBuf + 48)];
                bindOffset = RowStride * 4;
                short rcR2 = SQLFetchScroll(stRow, SQL_FETCH_NEXT, 0);
                int[] batch2 = [*(int*)(rawBuf + 64), *(int*)(rawBuf + 80), *(int*)(rawBuf + 96), *(int*)(rawBuf + 112)];
                _ = SQLFreeHandle(SQL_HANDLE_STMT, stRow);

                steps.Add(new NativeProbeStep
                {
                    Name = "FetchArrays.column-wise-row-wise-bind-offset",
                    Status = "OK",
                    Data = ToJson(new
                    {
                        columnWiseBatches = colBatches,
                        rowWise = new { batch1Rc = RcName(rcR1), batch1, batch2Offset64Rc = RcName(rcR2), batch2 },
                    }),
                });
            }

            // 4. SQLGetData matrix: 0/1/7/10-byte, 3-byte chunking (01004), long Memo, zero-len buffer, NULL, out-of-order, post-exhaustion, block rowset
            {
                var getDataChecks = new List<object>();
                // Create temp table with exact 0/1/7/10-byte binary & text + embedded NUL test
                _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint stPrep);
                _ = ExecDirect(stPrep, "CREATE TABLE Gdt (ID LONG PRIMARY KEY, T TEXT(50), B LONGBINARY)");
                _ = ExecDirect(stPrep, "INSERT INTO Gdt VALUES (1, '', NULL)");
                _ = ExecDirect(stPrep, "INSERT INTO Gdt VALUES (2, 'A', NULL)");
                _ = ExecDirect(stPrep, "INSERT INTO Gdt VALUES (3, '1234567', NULL)");
                _ = ExecDirect(stPrep, "INSERT INTO Gdt VALUES (4, '0123456789', NULL)");
                _ = SQLFreeHandle(SQL_HANDLE_STMT, stPrep);

                // Update binary lengths via SQLBindParameter (0, 1, 7, 10 bytes)
                byte[][] bins = [[], [0xAB], [1, 2, 3, 4, 5, 6, 7], [0, 1, 2, 0, 4, 5, 6, 7, 8, 9]];
                for (int i = 0; i < bins.Length; i++)
                {
                    _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint stU);
                    _ = Prepare(stU, "UPDATE Gdt SET B = ? WHERE ID = ?");
                    long bLen = bins[i].Length;
                    int rowId = i + 1;
                    long idLen = 4;
                    fixed (byte* pBin = bins[i].Length == 0 ? new byte[1] : bins[i])
                    {
                        _ = SQLBindParameter(stU, 1, SQL_PARAM_INPUT, SQL_C_BINARY, SQL_LONGVARBINARY, (ulong)Math.Max(1, bins[i].Length), 0, pBin, bins[i].Length, &bLen);
                        _ = SQLBindParameter(stU, 2, SQL_PARAM_INPUT, SQL_C_SLONG, SQL_INTEGER, 0, 0, &rowId, 4, &idLen);
                        _ = SQLExecute(stU);
                    }
                    _ = SQLFreeHandle(SQL_HANDLE_STMT, stU);
                }

                // Read back 0/1/7/10-byte binary in 3-byte chunks + text in 8-byte (3 UTF-16 chars + NUL) chunks
                _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint stG);
                _ = ExecDirect(stG, "SELECT ID, T, B FROM Gdt ORDER BY ID");
                char* zBuf = stackalloc char[1];
                char* tBuf = stackalloc char[4];
                byte* bBuf = stackalloc byte[3];
                while (SQLFetch(stG) is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO)
                {
                    int rowId = 0;
                    _ = SQLGetData(stG, 1, SQL_C_SLONG, &rowId, 4, out _);
                    // Zero-length probe on col 2
                    short rcZero = SQLGetData(stG, 2, SQL_C_WCHAR, zBuf, 0, out long zeroInd);
                    var zeroDiags = rcZero != SQL_SUCCESS ? ReadDiags(SQL_HANDLE_STMT, stG) : [];
                    // Chunked WCHAR (8 bytes = 3 chars + NUL)
                    var tChunks = new List<object>();
                    for (int k = 0; k < 8; k++)
                    {
                        short rcT = SQLGetData(stG, 2, SQL_C_WCHAR, tBuf, 8, out long tInd);
                        tChunks.Add(new { rc = RcName(rcT), ind = tInd, text = rcT is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO ? Marshal.PtrToStringUni((nint)tBuf) : null, sqlStates = rcT != SQL_SUCCESS && rcT != SQL_NO_DATA ? ReadDiags(SQL_HANDLE_STMT, stG) : [] });
                        if (rcT is SQL_SUCCESS or SQL_NO_DATA or SQL_ERROR) break;
                    }
                    // Post-exhaustion call on col 2
                    short rcPostT = SQLGetData(stG, 2, SQL_C_WCHAR, tBuf, 8, out long postInd);

                    // Chunked BINARY (3 bytes)
                    var bChunks = new List<object>();
                    for (int k = 0; k < 8; k++)
                    {
                        short rcB = SQLGetData(stG, 3, SQL_C_BINARY, bBuf, 3, out long bInd);
                        int got = rcB == SQL_SUCCESS_WITH_INFO ? 3 : (rcB == SQL_SUCCESS && bInd >= 0 ? (int)Math.Min(bInd, 3) : 0);
                        bChunks.Add(new { rc = RcName(rcB), ind = bInd, hex = got > 0 ? Convert.ToHexStringLower(new ReadOnlySpan<byte>(bBuf, got)) : "", sqlStates = rcB != SQL_SUCCESS && rcB != SQL_NO_DATA ? ReadDiags(SQL_HANDLE_STMT, stG) : [] });
                        if (rcB is SQL_SUCCESS or SQL_NO_DATA or SQL_ERROR) break;
                    }
                    getDataChecks.Add(new { rowId, zeroLenProbe = new { rc = RcName(rcZero), ind = zeroInd, diags = zeroDiags }, textChunks = tChunks, postExhaustionTextRc = RcName(rcPostT), postInd, binaryChunks = bChunks });
                }
                _ = SQLFreeHandle(SQL_HANDLE_STMT, stG);

                // NULL, long Memo, and out-of-order column check on Items
                _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint stI);
                _ = ExecDirect(stI, "SELECT ID, Code, Txt, M FROM Items ORDER BY ID");
                // Row 1: out-of-order (col 3 then col 2)
                _ = SQLFetch(stI);
                char* oooBuf = stackalloc char[128];
                short rcCol3 = SQLGetData(stI, 3, SQL_C_WCHAR, oooBuf, 256, out long ind3);
                string col3Val = Marshal.PtrToStringUni((nint)oooBuf) ?? "";
                short rcCol2After3 = SQLGetData(stI, 2, SQL_C_WCHAR, oooBuf, 256, out long ind2);
                var oooDiags = rcCol2After3 != SQL_SUCCESS ? ReadDiags(SQL_HANDLE_STMT, stI) : [];
                // Row 2: NULL values
                _ = SQLFetch(stI);
                short rcNullTxt = SQLGetData(stI, 3, SQL_C_WCHAR, oooBuf, 256, out long nullInd);
                // Row 3..4: long Memo on Row 4
                _ = SQLFetch(stI);
                _ = SQLFetch(stI);
                char* memoBuf = stackalloc char[65]; // 130 bytes = 64 chars + NUL
                int memoChunks = 0, memoTotalChars = 0;
                long firstMemoInd = 0;
                while (memoChunks < 200)
                {
                    short rcM = SQLGetData(stI, 4, SQL_C_WCHAR, memoBuf, 130, out long mInd);
                    if (memoChunks == 0) firstMemoInd = mInd;
                    if (rcM == SQL_NO_DATA || rcM == SQL_ERROR) break;
                    memoChunks++;
                    memoTotalChars += (Marshal.PtrToStringUni((nint)memoBuf) ?? "").Length;
                    if (rcM == SQL_SUCCESS) break;
                }
                _ = SQLFreeHandle(SQL_HANDLE_STMT, stI);

                // Block rowset SQLGetData (NotModelled.OdbcGetDataBlockRowset)
                _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint stBlk);
                _ = SQLSetStmtAttrW(stBlk, SQL_ATTR_CURSOR_TYPE, (nint)3, 0);
                _ = SQLSetStmtAttrW(stBlk, SQL_ATTR_ROW_ARRAY_SIZE, (nint)3, 0);
                _ = ExecDirect(stBlk, "SELECT ID, Code FROM Items ORDER BY ID");
                short rcBlkFetch = SQLFetchScroll(stBlk, SQL_FETCH_NEXT, 0);
                int blkId = 0;
                short rcBlkGetNoPos = SQLGetData(stBlk, 1, SQL_C_SLONG, &blkId, 4, out long blkIndNoPos);
                var blkNoPosDiags = rcBlkGetNoPos != SQL_SUCCESS ? ReadDiags(SQL_HANDLE_STMT, stBlk) : [];
                short rcSetPos = SQLSetPos(stBlk, 2, SQL_POSITION, SQL_LOCK_NO_CHANGE);
                int blkId2 = 0;
                short rcBlkGetAfterPos = SQLGetData(stBlk, 1, SQL_C_SLONG, &blkId2, 4, out long blkIndAfterPos);
                var blkAfterPosDiags = rcBlkGetAfterPos != SQL_SUCCESS ? ReadDiags(SQL_HANDLE_STMT, stBlk) : [];
                _ = SQLFreeHandle(SQL_HANDLE_STMT, stBlk);

                steps.Add(new NativeProbeStep
                {
                    Name = "SQLGetData.full-matrix-and-block-rowset",
                    Status = "OK",
                    Data = ToJson(new
                    {
                        exactSizesAndChunking = getDataChecks,
                        outOfOrder = new { col3Rc = RcName(rcCol3), col3Val, col2After3Rc = RcName(rcCol2After3), ind2, diags = oooDiags },
                        nullValue = new { rc = RcName(rcNullTxt), ind = nullInd },
                        longMemoRow4 = new { firstInd = firstMemoInd, chunks = memoChunks, totalCharsRead = memoTotalChars },
                        blockRowset = new
                        {
                            fetchRc = RcName(rcBlkFetch),
                            getDataWithoutSetPosRc = RcName(rcBlkGetNoPos),
                            blkIdNoPos = blkId,
                            blkIndNoPos,
                            noPosDiags = blkNoPosDiags,
                            setPos2Rc = RcName(rcSetPos),
                            getDataAfterSetPosRc = RcName(rcBlkGetAfterPos),
                            blkIdAfterPos = blkId2,
                            blkIndAfterPos,
                            afterPosDiags = blkAfterPosDiags,
                        },
                    }),
                });
            }

            // 5. SQL_DATA_AT_EXEC / SQLParamData / SQLPutData (3+4 pieces, empty, NULL) + Output parameter probe
            {
                _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint stDae);
                _ = ExecDirect(stDae, "CREATE TABLE Dae (ID LONG PRIMARY KEY, Txt TEXT(50), B LONGBINARY)");
                _ = SQLFreeHandle(SQL_HANDLE_STMT, stDae);

                var daeResults = new List<object>();
                byte* b1 = stackalloc byte[3] { 1, 2, 3 };
                byte* b2 = stackalloc byte[4] { 4, 5, 6, 7 };
                byte* b0 = stackalloc byte[1];
                foreach (int mode in new[] { 1 /* 3+4 pieces */, 2 /* empty */, 3 /* NULL */ })
                {
                    _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint st);
                    _ = Prepare(st, "INSERT INTO Dae (ID, Txt, B) VALUES (?, ?, ?)");
                    int idVal = mode;
                    long idLen = 4;
                    long txtDae = SQL_DATA_AT_EXEC;
                    long binDae = mode == 1 ? SQL_LEN_DATA_AT_EXEC_OFFSET - 7 : SQL_DATA_AT_EXEC;
                    _ = SQLBindParameter(st, 1, SQL_PARAM_INPUT, SQL_C_SLONG, SQL_INTEGER, 0, 0, &idVal, 4, &idLen);
                    _ = SQLBindParameter(st, 2, SQL_PARAM_INPUT, SQL_C_WCHAR, SQL_WVARCHAR, 50, 0, (void*)102, 0, &txtDae);
                    _ = SQLBindParameter(st, 3, SQL_PARAM_INPUT, SQL_C_BINARY, SQL_LONGVARBINARY, 64, 0, (void*)103, 0, &binDae);
                    short rcExec = SQLExecute(st);
                    var tokenSeq = new List<long>();
                    short rcPd = rcExec;
                    while (rcPd == SQL_NEED_DATA)
                    {
                        rcPd = SQLParamData(st, out nint tok);
                        if (rcPd != SQL_NEED_DATA) break;
                        tokenSeq.Add(tok);
                        if (tok == 102)
                        {
                            if (mode == 1)
                            {
                                fixed (char* p1 = "abc") _ = SQLPutData(st, p1, 6);
                                fixed (char* p2 = "defg") _ = SQLPutData(st, p2, 8);
                            }
                            else if (mode == 2)
                            {
                                fixed (char* p0 = "") _ = SQLPutData(st, p0, 0);
                            }
                            else
                            {
                                _ = SQLPutData(st, null, SQL_NULL_DATA);
                            }
                        }
                        else if (tok == 103)
                        {
                            if (mode == 1)
                            {
                                _ = SQLPutData(st, b1, 3);
                                _ = SQLPutData(st, b2, 4);
                            }
                            else if (mode == 2)
                            {
                                _ = SQLPutData(st, b0, 0);
                            }
                            else
                            {
                                _ = SQLPutData(st, null, SQL_NULL_DATA);
                            }
                        }
                    }
                    daeResults.Add(new { mode, execRc = RcName(rcExec), finalParamDataRc = RcName(rcPd), tokenSeq, diags = rcPd != SQL_SUCCESS ? ReadDiags(SQL_HANDLE_STMT, st) : [] });
                    _ = SQLFreeHandle(SQL_HANDLE_STMT, st);
                }

                // Read back inserted Dae rows
                var daeRows = new List<object>();
                _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint stRd);
                _ = ExecDirect(stRd, "SELECT ID, Txt, B FROM Dae ORDER BY ID");
                char* tb = stackalloc char[64];
                byte* bb = stackalloc byte[64];
                while (SQLFetch(stRd) is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO)
                {
                    int id = 0;
                    _ = SQLGetData(stRd, 1, SQL_C_SLONG, &id, 4, out _);
                    short rt = SQLGetData(stRd, 2, SQL_C_WCHAR, tb, 128, out long ti);
                    short rb = SQLGetData(stRd, 3, SQL_C_BINARY, bb, 64, out long bi);
                    daeRows.Add(new
                    {
                        id,
                        txt = ti == SQL_NULL_DATA ? null : Marshal.PtrToStringUni((nint)tb),
                        txtInd = ti,
                        binHex = bi == SQL_NULL_DATA ? null : Convert.ToHexStringLower(new ReadOnlySpan<byte>(bb, (int)Math.Max(0, Math.Min(bi, 64)))),
                        binInd = bi,
                    });
                }
                _ = SQLFreeHandle(SQL_HANDLE_STMT, stRd);

                // Output parameter probe (NotModelled.OdbcOutputParameter)
                _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint stOut);
                _ = Prepare(stOut, "SELECT ID FROM Items WHERE ID = ?");
                int outVal = 1;
                long outLen = 4;
                short rcBindOut = SQLBindParameter(stOut, 1, SQL_PARAM_OUTPUT, SQL_C_SLONG, SQL_INTEGER, 0, 0, &outVal, 4, &outLen);
                var bindOutDiags = rcBindOut != SQL_SUCCESS ? ReadDiags(SQL_HANDLE_STMT, stOut) : [];
                short rcBindInOut = SQLBindParameter(stOut, 1, SQL_PARAM_INPUT_OUTPUT, SQL_C_SLONG, SQL_INTEGER, 0, 0, &outVal, 4, &outLen);
                var bindInOutDiags = rcBindInOut != SQL_SUCCESS ? ReadDiags(SQL_HANDLE_STMT, stOut) : [];
                short rcExecInOut = rcBindInOut is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO ? SQLExecute(stOut) : SQL_ERROR;
                var execInOutDiags = rcExecInOut != SQL_SUCCESS ? ReadDiags(SQL_HANDLE_STMT, stOut) : [];
                _ = SQLFreeHandle(SQL_HANDLE_STMT, stOut);

                steps.Add(new NativeProbeStep
                {
                    Name = "SQL_DATA_AT_EXEC.and-output-parameter",
                    Status = "OK",
                    Data = ToJson(new
                    {
                        daeRuns = daeResults,
                        daeReadBack = daeRows,
                        outputParamProbe = new
                        {
                            bindOutputRc = RcName(rcBindOut),
                            bindOutputDiags = bindOutDiags,
                            bindInputOutputRc = RcName(rcBindInOut),
                            bindInputOutputDiags = bindInOutDiags,
                            execInputOutputRc = RcName(rcExecInOut),
                            execInputOutputDiags = execInOutDiags,
                        },
                    }),
                });
            }
        }
        finally
        {
            if (rcConn is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO) DisconnectAndFree(dbc);
            else if (dbc != 0) _ = SQLFreeHandle(SQL_HANDLE_DBC, dbc);
            _ = SQLFreeHandle(SQL_HANDLE_ENV, env);
        }
    }

    // --- Scenario 4: ODBC-TXN, ODBC-CANCEL, two connections, param array with middle conflict ---
    private static void RunTxnCancelDml(List<NativeProbeStep> steps, string accdbPath)
    {
        _ = AllocEnv(SQL_OV_ODBC3_80, out nint env);
        try
        {
            // 1. AUTOCOMMIT OFF: rollback + commit + independent reopen verification + ENV scope SQLEndTran
            {
                _ = DriverConnect(env, $"{DriverPrefix}Dbq={accdbPath};", out nint dbc1, out _, out _, out _);
                short rcAutoOff = SQLSetConnectAttrW(dbc1, SQL_ATTR_AUTOCOMMIT, (nint)SQL_AUTOCOMMIT_OFF, 0);
                _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc1, out nint st1);
                short rcInsRb = ExecDirect(st1, "INSERT INTO Seq (ID) VALUES (901)");
                int countDuringTxn = QueryScalarInt(dbc1, "SELECT COUNT(*) FROM Seq WHERE ID = 901");
                short rcRb = SQLEndTran(SQL_HANDLE_DBC, dbc1, SQL_ROLLBACK);
                int countAfterRbSame = QueryScalarInt(dbc1, "SELECT COUNT(*) FROM Seq WHERE ID = 901");

                // Insert 902 and commit via DBC
                short rcInsCm = ExecDirect(st1, "INSERT INTO Seq (ID) VALUES (902)");
                short rcCm = SQLEndTran(SQL_HANDLE_DBC, dbc1, SQL_COMMIT);

                // Insert 903 and commit via ENV scope
                short rcInsEnv = ExecDirect(st1, "INSERT INTO Seq (ID) VALUES (903)");
                short rcEnvCm = SQLEndTran(SQL_HANDLE_ENV, env, SQL_COMMIT);

                // Insert 904 and rollback via ENV scope
                short rcInsEnvRb = ExecDirect(st1, "INSERT INTO Seq (ID) VALUES (904)");
                short rcEnvRb = SQLEndTran(SQL_HANDLE_ENV, env, SQL_ROLLBACK);

                _ = SQLFreeHandle(SQL_HANDLE_STMT, st1);
                DisconnectAndFree(dbc1);

                // Independent reopen verification
                _ = DriverConnect(env, $"{DriverPrefix}Dbq={accdbPath};", out nint dbcCheck, out _, out _, out _);
                int c901 = QueryScalarInt(dbcCheck, "SELECT COUNT(*) FROM Seq WHERE ID = 901");
                int c902 = QueryScalarInt(dbcCheck, "SELECT COUNT(*) FROM Seq WHERE ID = 902");
                int c903 = QueryScalarInt(dbcCheck, "SELECT COUNT(*) FROM Seq WHERE ID = 903");
                int c904 = QueryScalarInt(dbcCheck, "SELECT COUNT(*) FROM Seq WHERE ID = 904");
                DisconnectAndFree(dbcCheck);

                steps.Add(new NativeProbeStep
                {
                    Name = "SQLEndTran.DBC-and-ENV-commit-rollback",
                    Status = "OK",
                    Data = ToJson(new
                    {
                        setAutoCommitOffRc = RcName(rcAutoOff),
                        insert901Rc = RcName(rcInsRb),
                        countDuringTxn,
                        dbcRollbackRc = RcName(rcRb),
                        countAfterRbSame,
                        insert902Rc = RcName(rcInsCm),
                        dbcCommitRc = RcName(rcCm),
                        insert903Rc = RcName(rcInsEnv),
                        envCommitRc = RcName(rcEnvCm),
                        insert904Rc = RcName(rcInsEnvRb),
                        envRollbackRc = RcName(rcEnvRb),
                        reopenCounts = new { id901 = c901, id902 = c902, id903 = c903, id904 = c904 },
                    }),
                });
            }

            // 2. Two connections visibility & write conflict
            {
                _ = DriverConnect(env, $"{DriverPrefix}Dbq={accdbPath};", out nint dbcA, out _, out _, out _);
                _ = DriverConnect(env, $"{DriverPrefix}Dbq={accdbPath};", out nint dbcB, out _, out _, out _);
                _ = SQLSetConnectAttrW(dbcA, SQL_ATTR_AUTOCOMMIT, (nint)SQL_AUTOCOMMIT_OFF, 0);
                _ = SQLAllocHandle(SQL_HANDLE_STMT, dbcA, out nint stA);
                short rcUpdA = ExecDirect(stA, "UPDATE Items SET Txt = 'uncommitted-A' WHERE ID = 1");
                string seenByB = QueryScalarString(dbcB, "SELECT Txt FROM Items WHERE ID = 1");
                _ = SQLAllocHandle(SQL_HANDLE_STMT, dbcB, out nint stB);
                short rcConflictB = ExecDirect(stB, "UPDATE Items SET Txt = 'conflict-B' WHERE ID = 1");
                var conflictDiags = rcConflictB != SQL_SUCCESS ? ReadDiags(SQL_HANDLE_STMT, stB) : [];
                _ = SQLEndTran(SQL_HANDLE_DBC, dbcA, SQL_ROLLBACK);
                _ = SQLFreeHandle(SQL_HANDLE_STMT, stB);
                _ = SQLFreeHandle(SQL_HANDLE_STMT, stA);
                DisconnectAndFree(dbcB);
                DisconnectAndFree(dbcA);

                steps.Add(new NativeProbeStep
                {
                    Name = "TwoConnections.visibility-and-conflict",
                    Status = "OK",
                    Data = ToJson(new
                    {
                        connAUpdateRc = RcName(rcUpdA),
                        connBReadDuringTxn = seenByB,
                        connBConflictUpdateRc = RcName(rcConflictB),
                        connBConflictDiags = conflictDiags,
                    }),
                });
            }

            // 3. SQLCancel on active cursor & mid-SQL_NEED_DATA
            {
                _ = DriverConnect(env, $"{DriverPrefix}Dbq={accdbPath};", out nint dbc, out _, out _, out _);
                _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint st);
                short rcExec = ExecDirect(st, "SELECT ID FROM Seq ORDER BY ID");
                short rcF1 = SQLFetch(st);
                short rcCancelCur = SQLCancel(st);
                short rcF2AfterCancel = SQLFetch(st);
                var afterCancelDiags = ReadDiags(SQL_HANDLE_STMT, st);

                // Mid-SQL_NEED_DATA cancel
                _ = Prepare(st, "INSERT INTO Seq (ID) VALUES (?)");
                long dae = SQL_DATA_AT_EXEC;
                _ = SQLBindParameter(st, 1, SQL_PARAM_INPUT, SQL_C_SLONG, SQL_INTEGER, 0, 0, (void*)77, 0, &dae);
                short rcNeed = SQLExecute(st);
                short rcCancelNeed = SQLCancel(st);
                _ = SQLFreeStmt(st, SQL_RESET_PARAMS);
                short rcFreshAfterCancel = ExecDirect(st, "SELECT COUNT(*) FROM Seq");
                short rcFreshFetch = SQLFetch(st);

                _ = SQLFreeHandle(SQL_HANDLE_STMT, st);
                DisconnectAndFree(dbc);

                steps.Add(new NativeProbeStep
                {
                    Name = "SQLCancel.active-cursor-and-need-data",
                    Status = "OK",
                    Data = ToJson(new
                    {
                        activeCursor = new
                        {
                            execRc = RcName(rcExec),
                            fetch1Rc = RcName(rcF1),
                            cancelRc = RcName(rcCancelCur),
                            fetchAfterCancelRc = RcName(rcF2AfterCancel),
                            fetchAfterCancelDiags = afterCancelDiags,
                        },
                        midNeedData = new
                        {
                            execRc = RcName(rcNeed),
                            cancelRc = RcName(rcCancelNeed),
                            freshExecAfterCancelRc = RcName(rcFreshAfterCancel),
                            freshFetchRc = RcName(rcFreshFetch),
                        },
                    }),
                });
            }

            // 4. Parameter array with middle unique-key conflict
            {
                _ = DriverConnect(env, $"{DriverPrefix}Dbq={accdbPath};", out nint dbc, out _, out _, out _);
                _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint st);
                _ = ExecDirect(st, "CREATE TABLE PArr (ID LONG PRIMARY KEY, Code TEXT(10) UNIQUE)");
                _ = ExecDirect(st, "INSERT INTO PArr VALUES (1, 'DUP')");
                _ = SQLFreeStmt(st, SQL_CLOSE);

                short rcPrep = Prepare(st, "INSERT INTO PArr (ID, Code) VALUES (?, ?)");
                int* ids = stackalloc int[3] { 10, 11, 12 };
                long* idLens = stackalloc long[3] { 4, 4, 4 };
                // Fixed-stride 12-char (24-byte) WCHAR array for 3 rows
                char* codes = stackalloc char[3 * 12];
                for (int i = 0; i < 36; i++) codes[i] = '\0';
                "OK1".AsSpan().CopyTo(new Span<char>(codes + 0, 12));
                "DUP".AsSpan().CopyTo(new Span<char>(codes + 12, 12));
                "OK3".AsSpan().CopyTo(new Span<char>(codes + 24, 12));
                long* codeLens = stackalloc long[3] { SQL_NTS, SQL_NTS, SQL_NTS };
                ushort* paramStatuses = stackalloc ushort[3] { 99, 99, 99 };
                ulong paramsProcessed = 0;

                short rcSetSize = SQLSetStmtAttrW(st, SQL_ATTR_PARAMSET_SIZE, (nint)3, 0);
                short rcSetStatus = SQLSetStmtAttrW(st, SQL_ATTR_PARAM_STATUS_PTR, (nint)paramStatuses, 0);
                short rcSetProc = SQLSetStmtAttrW(st, SQL_ATTR_PARAMS_PROCESSED_PTR, (nint)(&paramsProcessed), 0);
                _ = SQLBindParameter(st, 1, SQL_PARAM_INPUT, SQL_C_SLONG, SQL_INTEGER, 0, 0, ids, 4, idLens);
                _ = SQLBindParameter(st, 2, SQL_PARAM_INPUT, SQL_C_WCHAR, SQL_WVARCHAR, 10, 0, codes, 24, codeLens);
                short rcExec = SQLExecute(st);
                var diags = ReadDiags(SQL_HANDLE_STMT, st);
                _ = SQLFreeHandle(SQL_HANDLE_STMT, st);

                var landed = QueryAllRows(dbc, "SELECT ID, Code FROM PArr ORDER BY ID");
                DisconnectAndFree(dbc);

                steps.Add(new NativeProbeStep
                {
                    Name = "ParamArray.middle-unique-conflict",
                    Status = RcName(rcExec),
                    ReturnCode = rcExec,
                    Data = ToJson(new
                    {
                        prepareRc = RcName(rcPrep),
                        setParamsetSizeRc = RcName(rcSetSize),
                        setStatusPtrRc = RcName(rcSetStatus),
                        setProcessedPtrRc = RcName(rcSetProc),
                        execRc = RcName(rcExec),
                        paramsProcessed,
                        paramStatuses = new[] { paramStatuses[0], paramStatuses[1], paramStatuses[2] },
                        diags,
                        landedRows = landed,
                    }),
                });
            }
        }
        finally
        {
            _ = SQLFreeHandle(SQL_HANDLE_ENV, env);
        }
    }

    // --- Scenario 5: All 9 Mandatory ODBC Catalog Functions on ACCDB and MDB ---
    private static void RunCatalogFunctions(List<NativeProbeStep> steps, string accdbPath, string mdbPath)
    {
        _ = AllocEnv(SQL_OV_ODBC3_80, out nint env);
        try
        {
            foreach ((string flavor, string path) in new[] { ("accdb", accdbPath), ("mdb", mdbPath) })
            {
                short rcConn = DriverConnect(env, $"{DriverPrefix}Dbq={path};", out nint dbc, out _, out _, out _);
                try
                {
                    steps.Add(RunCatalogCall(dbc, $"{flavor}.SQLTablesW.all", st => SQLTablesW(st, null, 0, null, 0, null, 0, null, 0)));
                    steps.Add(RunCatalogCall(dbc, $"{flavor}.SQLTablesW.TABLE", st => CallTables(st, null, null, null, "TABLE")));
                    steps.Add(RunCatalogCall(dbc, $"{flavor}.SQLTablesW.VIEW", st => CallTables(st, null, null, null, "VIEW")));
                    steps.Add(RunCatalogCall(dbc, $"{flavor}.SQLTablesW.SYSTEM_TABLE", st => CallTables(st, null, null, null, "SYSTEM TABLE")));
                    steps.Add(RunCatalogCall(dbc, $"{flavor}.SQLTablesW.all-types-enum", st => CallTables(st, "", "", "", "%")));
                    steps.Add(RunCatalogCall(dbc, $"{flavor}.SQLTablesW.wildcard-Q-pct", st => CallTables(st, null, null, "Q%", null)));
                    steps.Add(RunCatalogCall(dbc, $"{flavor}.SQLColumnsW.Items", st => CallColumns(st, null, null, "Items", null)));
                    steps.Add(RunCatalogCall(dbc, $"{flavor}.SQLColumnsW.QSel", st => CallColumns(st, null, null, "QSel", null)));
                    steps.Add(RunCatalogCall(dbc, $"{flavor}.SQLStatisticsW.Items-UNIQUE-QUICK", st => CallStatistics(st, null, null, "Items", SQL_INDEX_UNIQUE, SQL_QUICK)));
                    steps.Add(RunCatalogCall(dbc, $"{flavor}.SQLStatisticsW.Items-ALL-ENSURE", st => CallStatistics(st, null, null, "Items", SQL_INDEX_ALL, SQL_ENSURE)));
                    steps.Add(RunCatalogCall(dbc, $"{flavor}.SQLPrimaryKeysW.Items", st => CallPrimaryKeys(st, null, null, "Items")));
                    steps.Add(RunCatalogCall(dbc, $"{flavor}.SQLPrimaryKeysW.Child", st => CallPrimaryKeys(st, null, null, "Child")));
                    steps.Add(RunCatalogCall(dbc, $"{flavor}.SQLForeignKeysW.PK-Items", st => CallForeignKeys(st, null, null, "Items", null, null, null)));
                    steps.Add(RunCatalogCall(dbc, $"{flavor}.SQLForeignKeysW.FK-Child", st => CallForeignKeys(st, null, null, null, null, null, "Child")));
                    steps.Add(RunCatalogCall(dbc, $"{flavor}.SQLGetTypeInfoW.ALL_TYPES", st => SQLGetTypeInfoW(st, SQL_ALL_TYPES)));
                    steps.Add(RunCatalogCall(dbc, $"{flavor}.SQLSpecialColumnsW.Items-BEST_ROWID", st => CallSpecialColumns(st, SQL_BEST_ROWID, null, null, "Items", SQL_SCOPE_CURROW, SQL_NULLABLE)));
                    steps.Add(RunCatalogCall(dbc, $"{flavor}.SQLSpecialColumnsW.Items-ROWVER", st => CallSpecialColumns(st, SQL_ROWVER, null, null, "Items", SQL_SCOPE_CURROW, SQL_NULLABLE)));
                    steps.Add(RunCatalogCall(dbc, $"{flavor}.SQLProceduresW.all", st => CallProcedures(st, null, null, null)));
                    steps.Add(RunCatalogCall(dbc, $"{flavor}.SQLProcedureColumnsW.QParam", st => CallProcedureColumns(st, null, null, "QParam", null)));
                    steps.Add(RunCatalogCall(dbc, $"{flavor}.SQLProcedureColumnsW.QMulti", st => CallProcedureColumns(st, null, null, "QMulti", null)));
                }
                finally
                {
                    if (rcConn is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO) DisconnectAndFree(dbc);
                    else if (dbc != 0) _ = SQLFreeHandle(SQL_HANDLE_DBC, dbc);
                }
            }
        }
        finally
        {
            _ = SQLFreeHandle(SQL_HANDLE_ENV, env);
        }
    }

    private static NativeProbeStep RunCatalogCall(nint dbc, string name, Func<nint, short> invoke)
    {
        _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint st);
        try
        {
            short rc = invoke(st);
            if (rc is not (SQL_SUCCESS or SQL_SUCCESS_WITH_INFO))
            {
                return new NativeProbeStep
                {
                    Name = name,
                    Status = RcName(rc),
                    ReturnCode = rc,
                    Data = ToJson(new { diags = ReadDiags(SQL_HANDLE_STMT, st) }),
                };
            }
            var result = ReadResultSet(st, maxRows: 120);
            return new NativeProbeStep
            {
                Name = name,
                Status = RcName(rc),
                ReturnCode = rc,
                Detail = $"cols={result.Columns.Count}, rows={result.Rows.Count}",
                Data = ToJson(result),
            };
        }
        finally
        {
            _ = SQLFreeHandle(SQL_HANDLE_STMT, st);
        }
    }

    private sealed record ResultSetDump(List<object> Columns, List<Dictionary<string, string?>> Rows, bool Truncated);

    private static ResultSetDump ReadResultSet(nint st, int maxRows)
    {
        _ = SQLNumResultCols(st, out short numCols);
        var cols = new List<object>(numCols);
        var colNames = new string[numCols];
        char* nameBuf = stackalloc char[128];
        for (short c = 1; c <= numCols; c++)
        {
            _ = SQLDescribeColW(st, (ushort)c, nameBuf, 128, out short nameLen, out short sqlType, out ulong colSize, out short decDigits, out short nullable);
            string colName = new(nameBuf, 0, Math.Min(nameLen, (short)127));
            colNames[c - 1] = colName;
            cols.Add(new { ordinal = c, name = colName, sqlType, colSize, decDigits, nullable });
        }

        var rows = new List<Dictionary<string, string?>>();
        bool truncated = false;
        char* valBuf = stackalloc char[1024];
        while (true)
        {
            short rcF = SQLFetch(st);
            if (rcF is not (SQL_SUCCESS or SQL_SUCCESS_WITH_INFO)) break;
            if (rows.Count >= maxRows)
            {
                truncated = true;
                break;
            }
            var row = new Dictionary<string, string?>(StringComparer.Ordinal);
            for (short c = 1; c <= numCols; c++)
            {
                short rcG = SQLGetData(st, (ushort)c, SQL_C_WCHAR, valBuf, 2048, out long ind);
                string? val = (rcG is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO) && ind != SQL_NULL_DATA
                    ? Marshal.PtrToStringUni((nint)valBuf)
                    : null;
                // Sanitize full attempt path in TABLE_CAT / PROCEDURE_CAT so records stay portable & readable
                if (val is not null && val.Contains(@"\inputs\", StringComparison.OrdinalIgnoreCase))
                {
                    int idx = val.IndexOf(@"\inputs\", StringComparison.OrdinalIgnoreCase);
                    val = "<attempt>" + val[idx..];
                }
                row[colNames[c - 1]] = val;
            }
            rows.Add(row);
        }
        return new ResultSetDump(cols, rows, truncated);
    }

    private static short ExecDirect(nint st, string sql)
    {
        fixed (char* p = sql) return SQLExecDirectW(st, p, SQL_NTS);
    }

    private static short Prepare(nint st, string sql)
    {
        fixed (char* p = sql) return SQLPrepareW(st, p, SQL_NTS);
    }

    private static int QueryScalarInt(nint dbc, string sql)
    {
        _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint st);
        try
        {
            if (ExecDirect(st, sql) is not (SQL_SUCCESS or SQL_SUCCESS_WITH_INFO)) return -1;
            if (SQLFetch(st) is not (SQL_SUCCESS or SQL_SUCCESS_WITH_INFO)) return -1;
            int val = -1;
            _ = SQLGetData(st, 1, SQL_C_SLONG, &val, 4, out _);
            return val;
        }
        finally { _ = SQLFreeHandle(SQL_HANDLE_STMT, st); }
    }

    private static string QueryScalarString(nint dbc, string sql)
    {
        _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint st);
        try
        {
            if (ExecDirect(st, sql) is not (SQL_SUCCESS or SQL_SUCCESS_WITH_INFO)) return "<error>";
            if (SQLFetch(st) is not (SQL_SUCCESS or SQL_SUCCESS_WITH_INFO)) return "<nodata>";
            char* buf = stackalloc char[256];
            _ = SQLGetData(st, 1, SQL_C_WCHAR, buf, 512, out long ind);
            return ind == SQL_NULL_DATA ? "<null>" : (Marshal.PtrToStringUni((nint)buf) ?? "");
        }
        finally { _ = SQLFreeHandle(SQL_HANDLE_STMT, st); }
    }

    private static ResultSetDump QueryAllRows(nint dbc, string sql)
    {
        _ = SQLAllocHandle(SQL_HANDLE_STMT, dbc, out nint st);
        try
        {
            _ = ExecDirect(st, sql);
            return ReadResultSet(st, 50);
        }
        finally { _ = SQLFreeHandle(SQL_HANDLE_STMT, st); }
    }

    private static string SanitizePath(string s, string attemptDir) =>
        string.IsNullOrEmpty(s) ? s : s.Replace(attemptDir, "<attempt>", StringComparison.OrdinalIgnoreCase);

    private static short CallTables(nint st, string? cat, string? sch, string? tbl, string? types)
    {
        fixed (char* pCat = cat)
        fixed (char* pSch = sch)
        fixed (char* pTbl = tbl)
        fixed (char* pTyp = types)
            return SQLTablesW(st, pCat, cat is null ? (short)0 : SQL_NTS, pSch, sch is null ? (short)0 : SQL_NTS, pTbl, tbl is null ? (short)0 : SQL_NTS, pTyp, types is null ? (short)0 : SQL_NTS);
    }

    private static short CallColumns(nint st, string? cat, string? sch, string? tbl, string? col)
    {
        fixed (char* pCat = cat)
        fixed (char* pSch = sch)
        fixed (char* pTbl = tbl)
        fixed (char* pCol = col)
            return SQLColumnsW(st, pCat, cat is null ? (short)0 : SQL_NTS, pSch, sch is null ? (short)0 : SQL_NTS, pTbl, tbl is null ? (short)0 : SQL_NTS, pCol, col is null ? (short)0 : SQL_NTS);
    }

    private static short CallStatistics(nint st, string? cat, string? sch, string tbl, ushort unique, ushort reserved)
    {
        fixed (char* pCat = cat)
        fixed (char* pSch = sch)
        fixed (char* pTbl = tbl)
            return SQLStatisticsW(st, pCat, cat is null ? (short)0 : SQL_NTS, pSch, sch is null ? (short)0 : SQL_NTS, pTbl, SQL_NTS, unique, reserved);
    }

    private static short CallPrimaryKeys(nint st, string? cat, string? sch, string tbl)
    {
        fixed (char* pCat = cat)
        fixed (char* pSch = sch)
        fixed (char* pTbl = tbl)
            return SQLPrimaryKeysW(st, pCat, cat is null ? (short)0 : SQL_NTS, pSch, sch is null ? (short)0 : SQL_NTS, pTbl, SQL_NTS);
    }

    private static short CallForeignKeys(nint st, string? pkCat, string? pkSch, string? pkTbl, string? fkCat, string? fkSch, string? fkTbl)
    {
        fixed (char* pPkC = pkCat)
        fixed (char* pPkS = pkSch)
        fixed (char* pPkT = pkTbl)
        fixed (char* pFkC = fkCat)
        fixed (char* pFkS = fkSch)
        fixed (char* pFkT = fkTbl)
            return SQLForeignKeysW(st, pPkC, pkCat is null ? (short)0 : SQL_NTS, pPkS, pkSch is null ? (short)0 : SQL_NTS, pPkT, pkTbl is null ? (short)0 : SQL_NTS,
                pFkC, fkCat is null ? (short)0 : SQL_NTS, pFkS, fkSch is null ? (short)0 : SQL_NTS, pFkT, fkTbl is null ? (short)0 : SQL_NTS);
    }

    private static short CallSpecialColumns(nint st, ushort idType, string? cat, string? sch, string tbl, ushort scope, ushort nullable)
    {
        fixed (char* pCat = cat)
        fixed (char* pSch = sch)
        fixed (char* pTbl = tbl)
            return SQLSpecialColumnsW(st, idType, pCat, cat is null ? (short)0 : SQL_NTS, pSch, sch is null ? (short)0 : SQL_NTS, pTbl, SQL_NTS, scope, nullable);
    }

    private static short CallProcedures(nint st, string? cat, string? sch, string? proc)
    {
        fixed (char* pCat = cat)
        fixed (char* pSch = sch)
        fixed (char* pProc = proc)
            return SQLProceduresW(st, pCat, cat is null ? (short)0 : SQL_NTS, pSch, sch is null ? (short)0 : SQL_NTS, pProc, proc is null ? (short)0 : SQL_NTS);
    }

    private static short CallProcedureColumns(nint st, string? cat, string? sch, string? proc, string? col)
    {
        fixed (char* pCat = cat)
        fixed (char* pSch = sch)
        fixed (char* pProc = proc)
        fixed (char* pCol = col)
            return SQLProcedureColumnsW(st, pCat, cat is null ? (short)0 : SQL_NTS, pSch, sch is null ? (short)0 : SQL_NTS, pProc, proc is null ? (short)0 : SQL_NTS, pCol, col is null ? (short)0 : SQL_NTS);
    }

    // --- Real Windows x64 odbc32.dll P/Invokes ---
    [DllImport("odbc32.dll")]
    private static extern short SQLAllocHandle(short handleType, nint inputHandle, out nint outputHandle);

    [DllImport("odbc32.dll")]
    private static extern short SQLFreeHandle(short handleType, nint handle);

    [DllImport("odbc32.dll")]
    private static extern short SQLSetEnvAttr(nint envHandle, int attribute, nint value, int stringLength);

    [DllImport("odbc32.dll")]
    private static extern short SQLGetEnvAttr(nint envHandle, int attribute, void* valuePtr, int bufferLength, out int stringLength);

    [DllImport("odbc32.dll")]
    private static extern short SQLDriversW(nint envHandle, ushort direction, char* driverDesc, short bufLen1, out short descLen, char* driverAttrs, short bufLen2, out short attrLen);

    [DllImport("odbc32.dll")]
    private static extern short SQLDriverConnectW(nint dbc, nint hwnd, char* inConnStr, short inLen, char* outConnStr, short outBufMax, out short outLen, ushort driverCompletion);

    [DllImport("odbc32.dll")]
    private static extern short SQLDisconnect(nint dbc);

    [DllImport("odbc32.dll")]
    private static extern short SQLGetInfoW(nint dbc, ushort infoType, void* infoValuePtr, short bufferLength, out short stringLength);

    [DllImport("odbc32.dll")]
    private static extern short SQLGetFunctions(nint dbc, ushort functionId, ushort* supportedPtr);

    [DllImport("odbc32.dll")]
    private static extern short SQLSetConnectAttrW(nint dbc, int attribute, nint valuePtr, int stringLength);

    [DllImport("odbc32.dll")]
    private static extern short SQLGetConnectAttrW(nint dbc, int attribute, void* valuePtr, int bufferLength, out int stringLength);

    [DllImport("odbc32.dll")]
    private static extern short SQLSetStmtAttrW(nint stmt, int attribute, nint valuePtr, int stringLength);

    [DllImport("odbc32.dll")]
    private static extern short SQLGetStmtAttrW(nint stmt, int attribute, void* valuePtr, int bufferLength, out int stringLength);

    [DllImport("odbc32.dll")]
    private static extern short SQLGetDescFieldW(nint desc, short recNumber, short fieldId, void* valuePtr, int bufferLength, out int stringLength);

    [DllImport("odbc32.dll")]
    private static extern short SQLSetDescFieldW(nint desc, short recNumber, short fieldId, nint valuePtr, int bufferLength);

    [DllImport("odbc32.dll")]
    private static extern short SQLGetDescRecW(nint desc, short recNumber, char* name, short bufLen, out short strLen, out short type, out short subType, out long length, out short precision, out short scale, out short nullable);

    [DllImport("odbc32.dll")]
    private static extern short SQLCopyDesc(nint sourceDesc, nint targetDesc);

    [DllImport("odbc32.dll")]
    private static extern short SQLPrepareW(nint stmt, char* statementText, int textLength);

    [DllImport("odbc32.dll")]
    private static extern short SQLExecDirectW(nint stmt, char* statementText, int textLength);

    [DllImport("odbc32.dll")]
    private static extern short SQLExecute(nint stmt);

    [DllImport("odbc32.dll")]
    private static extern short SQLNumResultCols(nint stmt, out short columnCount);

    [DllImport("odbc32.dll")]
    private static extern short SQLDescribeColW(nint stmt, ushort colNum, char* colName, short bufLen, out short nameLen, out short dataType, out ulong colSize, out short decDigits, out short nullable);

    [DllImport("odbc32.dll")]
    private static extern short SQLBindCol(nint stmt, ushort colNum, short targetType, void* targetValuePtr, long bufferLength, long* strLenOrInd);

    [DllImport("odbc32.dll")]
    private static extern short SQLBindParameter(nint stmt, ushort paramNum, short ioType, short valueType, short paramType, ulong colSize, short decDigits, void* paramValuePtr, long bufferLength, long* strLenOrIndPtr);

    [DllImport("odbc32.dll")]
    private static extern short SQLFetch(nint stmt);

    [DllImport("odbc32.dll")]
    private static extern short SQLFetchScroll(nint stmt, short fetchOrientation, long fetchOffset);

    [DllImport("odbc32.dll")]
    private static extern short SQLSetPos(nint stmt, ulong rowNumber, ushort operation, ushort lockType);

    [DllImport("odbc32.dll")]
    private static extern short SQLGetData(nint stmt, ushort colNum, short targetType, void* targetValuePtr, long bufferLength, out long strLenOrInd);

    [DllImport("odbc32.dll")]
    private static extern short SQLParamData(nint stmt, out nint valuePtr);

    [DllImport("odbc32.dll")]
    private static extern short SQLPutData(nint stmt, void* dataPtr, long strLenOrInd);

    [DllImport("odbc32.dll")]
    private static extern short SQLFreeStmt(nint stmt, ushort option);

    [DllImport("odbc32.dll")]
    private static extern short SQLCancel(nint stmt);

    [DllImport("odbc32.dll")]
    private static extern short SQLEndTran(short handleType, nint handle, short completionType);

    [DllImport("odbc32.dll")]
    private static extern short SQLGetDiagRecW(short handleType, nint handle, short recNumber, char* sqlState, out int nativeError, char* messageText, short bufferLength, out short textLength);

    [DllImport("odbc32.dll")]
    private static extern short SQLGetDiagFieldW(short handleType, nint handle, short recNumber, short diagId, void* diagInfoPtr, short bufferLength, out short stringLength);

    [DllImport("odbc32.dll")]
    private static extern short SQLTablesW(nint stmt, char* cat, short catLen, char* sch, short schLen, char* tbl, short tblLen, char* types, short typesLen);

    [DllImport("odbc32.dll")]
    private static extern short SQLColumnsW(nint stmt, char* cat, short catLen, char* sch, short schLen, char* tbl, short tblLen, char* col, short colLen);

    [DllImport("odbc32.dll")]
    private static extern short SQLStatisticsW(nint stmt, char* cat, short catLen, char* sch, short schLen, char* tbl, short tblLen, ushort unique, ushort reserved);

    [DllImport("odbc32.dll")]
    private static extern short SQLPrimaryKeysW(nint stmt, char* cat, short catLen, char* sch, short schLen, char* tbl, short tblLen);

    [DllImport("odbc32.dll")]
    private static extern short SQLForeignKeysW(nint stmt, char* pkCat, short pkCatLen, char* pkSch, short pkSchLen, char* pkTbl, short pkTblLen, char* fkCat, short fkCatLen, char* fkSch, short fkSchLen, char* fkTbl, short fkTblLen);

    [DllImport("odbc32.dll")]
    private static extern short SQLGetTypeInfoW(nint stmt, short dataType);

    [DllImport("odbc32.dll")]
    private static extern short SQLSpecialColumnsW(nint stmt, ushort idType, char* cat, short catLen, char* sch, short schLen, char* tbl, short tblLen, ushort scope, ushort nullable);

    [DllImport("odbc32.dll")]
    private static extern short SQLProceduresW(nint stmt, char* cat, short catLen, char* sch, short schLen, char* proc, short procLen);

    [DllImport("odbc32.dll")]
    private static extern short SQLProcedureColumnsW(nint stmt, char* cat, short catLen, char* sch, short schLen, char* proc, short procLen, char* col, short colLen);
}
