using System.Runtime.InteropServices;
using CalcDb.Com.Odbc;
using CalcDb.Evidence;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using static CalcDb.Com.Odbc.OdbcAbiConstants;

namespace CalcDb.Com.Tests;

/// <summary>
/// Construction-slice tests for <c>W-L6/mutation-transaction-cancel</c> (<c>p2bs</c>; II-14 §§31–35, F-180, F-181;
/// II-16 §§23–24; A-02 <c>R-ODBC-1</c>: <c>ODBC-NEEDDATA</c>, <c>ODBC-TXN</c>, <c>ODBC-CANCEL</c>,
/// <c>ODBC-DIAG</c>, <c>ODBC-CLIENT</c>; <c>T-PLAT-60</c>, <c>T-PLAT-62..64</c>).
/// Exercises DML/DDL, parameter-array middle-row failures, DAE on mutations, manual transactions &amp;
/// <c>SQLEndTran</c> (DBC &amp; multi-connection ENV + <c>W-05/resolution-live-rollback</c> uncertain recovery),
/// and lock-free cross-thread <c>SQLCancel</c>/<c>SQLCancelHandle</c> Figure F-181 races on real ACCDB and Jet 4 MDB files.
/// </summary>
public sealed unsafe class OdbcMutationTransactionCancelTests
{
    private const byte Canary = 0xA5;

    // Frozen repository fixtures (probes/fixtures.json; r-oledb-odbc/create-v2-accdb, create-v2-mdb):
    private const string OleDbV2AccdbSha = "3616122cce29bd4b057713e17102cbcde53bad9f8f4f28fb479849313e87615e";
    private const string OleDbV2MdbSha = "7bd7ceb48b5ea4897446fa758617b0f44b31a4aa4fe744c07dcb05ddbc8a523c";

    private static readonly OdbcFunctionTable Api = OdbcExports.GetFunctionTable();

    private static string ExtractFixture(string dir, string fileName, string sha256)
    {
        byte[] bytes = ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(sha256);
        string path = Path.Combine(dir, fileName);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static (nint Env, nint Dbc, nint Stmt) OpenWritableStmt(string dbPath, bool readOnly = false)
    {
        nint hEnv = 0, hDbc = 0, hStmt = 0;
        Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_ENV, SQL_NULL_HANDLE, &hEnv));
        Assert.Equal(SQL_SUCCESS, Api.SQLSetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, (void*)SQL_OV_ODBC3_80, 0));
        Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DBC, hEnv, &hDbc));
        ConnectDbc(hDbc, dbPath, readOnly);
        Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc, &hStmt));
        return (hEnv, hDbc, hStmt);
    }

    private static void ConnectDbc(nint hDbc, string dbPath, bool readOnly = false)
    {
        string connStr = readOnly
            ? $"Driver={{CalcDb ODBC Driver}};DBQ={{{dbPath}}};ReadOnly=1;"
            : $"Driver={{CalcDb ODBC Driver}};DBQ={{{dbPath}}};";
        fixed (char* pIn = connStr)
        {
            ushort* pOut = stackalloc ushort[512];
            short outLen = 0;
            Assert.Equal(SQL_SUCCESS, Api.SQLDriverConnectW(hDbc, 0, (ushort*)pIn, (short)connStr.Length, pOut, 512, &outLen, SQL_DRIVER_NOPROMPT));
        }
    }

    private static void CloseAll(nint hEnv, nint hDbc, nint hStmt)
    {
        if (hStmt != 0) Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_STMT, hStmt));
        if (hDbc != 0)
        {
            Api.SQLDisconnect(hDbc);
            Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc));
        }
        if (hEnv != 0) Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_ENV, hEnv));
    }

    private static short PrepareSql(nint hStmt, string sql)
    {
        fixed (char* p = sql)
        {
            return Api.SQLPrepareW(hStmt, (ushort*)p, sql.Length);
        }
    }

    private static short ExecDirectSql(nint hStmt, string sql)
    {
        fixed (char* p = sql)
        {
            return Api.SQLExecDirectW(hStmt, (ushort*)p, sql.Length);
        }
    }

    private static (string SqlState, int NativeError, string Message) ReadDiagRec(short handleType, nint handle, short recNumber = 1)
    {
        ushort* state = stackalloc ushort[6];
        ushort* msg = stackalloc ushort[512];
        int nativeErr = 0;
        short msgLen = 0;
        short rc = Api.SQLGetDiagRecW(handleType, handle, recNumber, state, &nativeErr, msg, 512, &msgLen);
        Assert.True(rc is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO, $"Expected diag record {recNumber}, got rc={rc}.");
        int chars = Math.Min((int)msgLen, 511);
        return (new string((char*)state, 0, 5), nativeErr, new string((char*)msg, 0, chars));
    }

    private static nint ReadDiagRowCount(nint hStmt)
    {
        nint val = -999;
        Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 0, SQL_DIAG_ROW_COUNT, &val, 0, null));
        return val;
    }

    private static (string FunctionName, int FunctionCode) ReadDiagDynamicFunction(nint hStmt)
    {
        ushort* buf = stackalloc ushort[64];
        short bytes = 0;
        Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 0, SQL_DIAG_DYNAMIC_FUNCTION, buf, 128, &bytes));
        int code = -999;
        Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 0, SQL_DIAG_DYNAMIC_FUNCTION_CODE, &code, 0, null));
        return (new string((char*)buf, 0, bytes / sizeof(ushort)), code);
    }

    private static int QueryScalarInt(string dbPath, string sql)
    {
        (nint hEnv, nint hDbc, nint hStmt) = OpenWritableStmt(dbPath, readOnly: true);
        try
        {
            Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, sql));
            int result = 0;
            nint ind = 0;
            Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 1, SQL_C_SLONG, &result, sizeof(int), &ind));
            Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt));
            Assert.Equal((nint)sizeof(int), ind);
            return result;
        }
        finally
        {
            CloseAll(hEnv, hDbc, hStmt);
        }
    }

    private static int QueryScalarIntOnStmt(nint hStmt, string sql)
    {
        Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, sql));
        int result = 0;
        nint ind = 0;
        Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 1, SQL_C_SLONG, &result, sizeof(int), &ind));
        Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt));
        Assert.Equal(SQL_SUCCESS, Api.SQLCloseCursor(hStmt));
        Assert.Equal(SQL_SUCCESS, Api.SQLFreeStmt(hStmt, SQL_UNBIND));
        return result;
    }

    private static byte* AllocGuarded(int payloadBytes, int guardBytes, out nint rawAlloc)
    {
        int total = payloadBytes + (guardBytes * 2);
        rawAlloc = Marshal.AllocHGlobal(total);
        new Span<byte>((void*)rawAlloc, total).Fill(Canary);
        return (byte*)rawAlloc + guardBytes;
    }

    private static void AssertGuardsIntact(nint rawAlloc, int payloadBytes, int guardBytes)
    {
        byte* raw = (byte*)rawAlloc;
        for (int i = 0; i < guardBytes; i++)
        {
            Assert.Equal(Canary, raw[i]);
            Assert.Equal(Canary, raw[guardBytes + payloadBytes + i]);
        }
    }

    // -------------------------------------------------------------------------
    // 1. DML + DDL execution over shared CalcDb.Sql ActionExecutor/DdlExecutor,
    //    SQLRowCount, SQL_DIAG_ROW_COUNT, persistence on ACCDB & Jet 4 MDB
    // -------------------------------------------------------------------------

    [Fact]
    public void Dml_and_Ddl_roundtrip_RowCount_DiagRowCount_and_persistence_on_accdb_and_mdb()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-dml-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "dml.accdb", OleDbV2AccdbSha);
            string mdbPath = ExtractFixture(tempDir, "dml.mdb", OleDbV2MdbSha);

            foreach (string dbPath in new[] { accdbPath, mdbPath })
            {
                (nint hEnv, nint hDbc, nint hStmt) = OpenWritableStmt(dbPath);
                try
                {
                    Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_DBC, hDbc, out OdbcConnectionHandle? dbcObj) && dbcObj is not null);
                    Assert.False(dbcObj.Identity.IsObservedDriverManager);

                    // CREATE TABLE -> SQLRowCount == 0, SQL_DIAG_ROW_COUNT == 0, SQL_DIAG_CREATE_TABLE.
                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "CREATE TABLE OdbcDdlT (K LONG CONSTRAINT PK_OdbcDdlT PRIMARY KEY, Label TEXT(40))"));
                    Assert.Equal((nint)0, ReadDiagRowCount(hStmt));
                    Assert.Equal(("CREATE TABLE", SQL_DIAG_CREATE_TABLE), ReadDiagDynamicFunction(hStmt));
                    nint rcCount = -1;
                    Assert.Equal(SQL_SUCCESS, Api.SQLRowCount(hStmt, &rcCount));
                    Assert.Equal((nint)0, rcCount);

                    // ALTER TABLE ADD COLUMN -> SQLRowCount == 0.
                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "ALTER TABLE OdbcDdlT ADD COLUMN Score LONG"));
                    Assert.Equal(("ALTER TABLE", SQL_DIAG_ALTER_TABLE), ReadDiagDynamicFunction(hStmt));
                    Assert.Equal(SQL_SUCCESS, Api.SQLRowCount(hStmt, &rcCount));
                    Assert.Equal((nint)0, rcCount);

                    // CREATE UNIQUE INDEX -> SQLRowCount == 0.
                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "CREATE UNIQUE INDEX IX_OdbcLabel ON OdbcDdlT (Label)"));
                    Assert.Equal(("CREATE INDEX", SQL_DIAG_CREATE_INDEX), ReadDiagDynamicFunction(hStmt));
                    Assert.Equal(SQL_SUCCESS, Api.SQLRowCount(hStmt, &rcCount));
                    Assert.Equal((nint)0, rcCount);

                    // Prepared parameterized INSERT -> SQLNumResultCols == 0, SQLNumParams == 3, SQLRowCount == 1.
                    Assert.Equal(SQL_SUCCESS, PrepareSql(hStmt, "INSERT INTO OdbcDdlT (K, Label, Score) VALUES (?, ?, ?)"));
                    short numCols = -1, numParams = -1;
                    Assert.Equal(SQL_SUCCESS, Api.SQLNumResultCols(hStmt, &numCols));
                    Assert.Equal((short)0, numCols);
                    Assert.Equal(SQL_SUCCESS, Api.SQLNumParams(hStmt, &numParams));
                    Assert.Equal((short)3, numParams);

                    int key = 10, score = 100;
                    nint indK = sizeof(int), indScore = sizeof(int), indLabel = SQL_NTS;
                    fixed (char* pLbl1 = "alpha")
                    {
                        Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 1, SQL_PARAM_INPUT, SQL_C_SLONG, SQL_INTEGER, 10, 0, &key, sizeof(int), &indK));
                        Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 2, SQL_PARAM_INPUT, SQL_C_WCHAR, SQL_WVARCHAR, 40, 0, pLbl1, 12, &indLabel));
                        Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 3, SQL_PARAM_INPUT, SQL_C_SLONG, SQL_INTEGER, 10, 0, &score, sizeof(int), &indScore));
                        Assert.Equal(SQL_SUCCESS, Api.SQLExecute(hStmt));
                        Assert.Equal((nint)1, ReadDiagRowCount(hStmt));
                        Assert.Equal(("INSERT", SQL_DIAG_INSERT), ReadDiagDynamicFunction(hStmt));
                        Assert.Equal(SQL_SUCCESS, Api.SQLRowCount(hStmt, &rcCount));
                        Assert.Equal((nint)1, rcCount);
                    }

                    // Reuse prepared INSERT for row 2.
                    key = 20;
                    score = 200;
                    fixed (char* pLbl2 = "beta")
                    {
                        Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 2, SQL_PARAM_INPUT, SQL_C_WCHAR, SQL_WVARCHAR, 40, 0, pLbl2, 10, &indLabel));
                        Assert.Equal(SQL_SUCCESS, Api.SQLExecute(hStmt));
                        Assert.Equal(SQL_SUCCESS, Api.SQLRowCount(hStmt, &rcCount));
                        Assert.Equal((nint)1, rcCount);
                    }

                    // Direct UPDATE -> SQLRowCount == 1.
                    Assert.Equal(SQL_SUCCESS, Api.SQLFreeStmt(hStmt, SQL_RESET_PARAMS));
                    int newScore = 250;
                    int updKey = 20;
                    Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 1, SQL_PARAM_INPUT, SQL_C_SLONG, SQL_INTEGER, 10, 0, &newScore, sizeof(int), &indScore));
                    Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 2, SQL_PARAM_INPUT, SQL_C_SLONG, SQL_INTEGER, 10, 0, &updKey, sizeof(int), &indK));
                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "UPDATE OdbcDdlT SET Score = ? WHERE K = ?"));
                    Assert.Equal((nint)1, ReadDiagRowCount(hStmt));
                    Assert.Equal(("UPDATE WHERE", SQL_DIAG_UPDATE_WHERE), ReadDiagDynamicFunction(hStmt));
                    Assert.Equal(SQL_SUCCESS, Api.SQLRowCount(hStmt, &rcCount));
                    Assert.Equal((nint)1, rcCount);

                    // SELECT ... INTO -> copies 2 rows, SQLRowCount == 2.
                    Assert.Equal(SQL_SUCCESS, Api.SQLFreeStmt(hStmt, SQL_RESET_PARAMS));
                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "SELECT K, Label, Score INTO OdbcCopy FROM OdbcDdlT"));
                    Assert.Equal((nint)2, ReadDiagRowCount(hStmt));
                    Assert.Equal(SQL_SUCCESS, Api.SQLRowCount(hStmt, &rcCount));
                    Assert.Equal((nint)2, rcCount);

                    // DELETE from OdbcCopy -> SQLRowCount == 1.
                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "DELETE FROM OdbcCopy WHERE K = 10"));
                    Assert.Equal((nint)1, ReadDiagRowCount(hStmt));
                    Assert.Equal(("DELETE WHERE", SQL_DIAG_DELETE_WHERE), ReadDiagDynamicFunction(hStmt));
                    Assert.Equal(SQL_SUCCESS, Api.SQLRowCount(hStmt, &rcCount));
                    Assert.Equal((nint)1, rcCount);

                    // DROP INDEX and DROP TABLE -> SQLRowCount == 0.
                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "DROP INDEX IX_OdbcLabel ON OdbcDdlT"));
                    Assert.Equal(("DROP INDEX", SQL_DIAG_DROP_INDEX), ReadDiagDynamicFunction(hStmt));
                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "DROP TABLE OdbcCopy"));
                    Assert.Equal(("DROP TABLE", SQL_DIAG_DROP_TABLE), ReadDiagDynamicFunction(hStmt));

                    // Unsupported verb (GRANT / CALL) refuses honestly with HYC00.
                    Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmtObj) && stmtObj is not null);
                    Assert.Equal(SQL_ERROR, ExecDirectSql(hStmt, "CALL SomeProc()"));
                    Assert.Equal("HYC00", ReadDiagRec(SQL_HANDLE_STMT, hStmt).SqlState);
                    Assert.Equal("NotModelled.OdbcUnsupportedStatement(CALL)", stmtObj.LastRefusalReason);
                }
                finally
                {
                    CloseAll(hEnv, hDbc, hStmt);
                }

                // Independent reopen proves durable file persistence on disk!
                Assert.Equal(2, QueryScalarInt(dbPath, "SELECT COUNT(*) FROM OdbcDdlT"));
                Assert.Equal(350, QueryScalarInt(dbPath, "SELECT SUM(Score) FROM OdbcDdlT"));
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 2. T-PLAT-60: Parameter-array DML with middle unique-key violation (23000),
    //    SQL_PARAM_IGNORE, exact SQLRowCount, per-set receipts & canary guards
    // -------------------------------------------------------------------------

    [Fact]
    public void ParamArrayDml_TPlat60_middle_unique_violation_ignored_set_and_manual_rollback_on_accdb_and_mdb()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-arr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "arr.accdb", OleDbV2AccdbSha);
            string mdbPath = ExtractFixture(tempDir, "arr.mdb", OleDbV2MdbSha);

            foreach (string dbPath in new[] { accdbPath, mdbPath })
            {
                (nint hEnv, nint hDbc, nint hStmt) = OpenWritableStmt(dbPath);
                const int guard = 16;
                byte* idBuf = AllocGuarded(4 * sizeof(int), guard, out nint rawId);
                byte* codeBuf = AllocGuarded(4 * 20, guard, out nint rawCode);
                byte* codeIndBuf = AllocGuarded(4 * sizeof(nint), guard, out nint rawInd);
                byte* opBuf = AllocGuarded(4 * sizeof(ushort), guard, out nint rawOp);
                byte* statusBuf = AllocGuarded(4 * sizeof(ushort), guard, out nint rawStatus);
                byte* procBuf = AllocGuarded(sizeof(nuint), guard, out nint rawProc);

                try
                {
                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "CREATE TABLE ArrItems (ID LONG CONSTRAINT PK_ArrItems PRIMARY KEY, Code TEXT(20))"));
                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "INSERT INTO ArrItems (ID, Code) VALUES (100, 'seed')"));

                    // Book II-14 §32 / T-PLAT-60 witness: 4 sets where set 2 violates PK (duplicate 100) and set 3 is ignored.
                    int* ids = (int*)idBuf;
                    ids[0] = 101;
                    ids[1] = 100; // duplicate PK -> 23000 / ACE 3022!
                    ids[2] = 102; // SQL_PARAM_IGNORE -> SQL_PARAM_UNUSED!
                    ids[3] = 103;

                    string[] codes = ["first", "dup-pk", "ignored", "third"];
                    nint* codeInds = (nint*)codeIndBuf;
                    for (int i = 0; i < 4; i++)
                    {
                        byte* cell = codeBuf + (i * 20);
                        new Span<byte>(cell, 20).Clear();
                        codes[i].AsSpan().CopyTo(new Span<char>(cell, 10));
                        codeInds[i] = SQL_NTS;
                    }

                    ushort* ops = (ushort*)opBuf;
                    ops[0] = SQL_PARAM_PROCEED;
                    ops[1] = SQL_PARAM_PROCEED;
                    ops[2] = SQL_PARAM_IGNORE;
                    ops[3] = SQL_PARAM_PROCEED;

                    ushort* statuses = (ushort*)statusBuf;
                    nuint* processed = (nuint*)procBuf;

                    Assert.Equal(SQL_SUCCESS, PrepareSql(hStmt, "INSERT INTO ArrItems (ID, Code) VALUES (?, ?)"));
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_PARAMSET_SIZE, (void*)4, 0));
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_PARAM_BIND_TYPE, (void*)SQL_PARAM_BIND_BY_COLUMN, 0));
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_PARAM_OPERATION_PTR, ops, 0));
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_PARAM_STATUS_PTR, statuses, 0));
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_PARAMS_PROCESSED_PTR, processed, 0));

                    Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 1, SQL_PARAM_INPUT, SQL_C_SLONG, SQL_INTEGER, 10, 0, ids, sizeof(int), null));
                    Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 2, SQL_PARAM_INPUT, SQL_C_WCHAR, SQL_WVARCHAR, 20, 0, codeBuf, 20, codeInds));

                    // Partial array success returns SQL_SUCCESS_WITH_INFO while preserving accepted sets 1 and 4.
                    Assert.Equal(SQL_SUCCESS_WITH_INFO, Api.SQLExecute(hStmt));
                    Assert.Equal((nuint)4, *processed);
                    Assert.Equal(SQL_PARAM_SUCCESS, statuses[0]);
                    Assert.Equal(SQL_PARAM_ERROR, statuses[1]);
                    Assert.Equal(SQL_PARAM_UNUSED, statuses[2]);
                    Assert.Equal(SQL_PARAM_SUCCESS, statuses[3]);

                    // Exact SQL_DIAG_ROW_COUNT and row-numbered 23000 diagnostic for set 2 (1-based row 2).
                    Assert.Equal((nint)2, ReadDiagRowCount(hStmt));
                    var diag = ReadDiagRec(SQL_HANDLE_STMT, hStmt, 1);
                    Assert.Equal("23000", diag.SqlState);
                    Assert.Equal(3022, diag.NativeError);
                    nint diagRow = 0;
                    Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 1, SQL_DIAG_ROW_NUMBER, &diagRow, 0, null));
                    Assert.Equal((nint)2, diagRow);

                    nint rowCount = -1;
                    Assert.Equal(SQL_SUCCESS, Api.SQLRowCount(hStmt, &rowCount));
                    Assert.Equal((nint)2, rowCount);

                    Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmtObj) && stmtObj is not null);
                    Assert.Equal(4, stmtObj.LastParameterSetReceipts.Count);
                    Assert.Equal(OdbcParameterSetDisposition.Succeeded, stmtObj.LastParameterSetReceipts[0].Disposition);
                    Assert.Equal(OdbcParameterSetDisposition.Failed, stmtObj.LastParameterSetReceipts[1].Disposition);
                    Assert.Equal("23000", stmtObj.LastParameterSetReceipts[1].SqlState);
                    Assert.Equal(OdbcParameterSetDisposition.Ignored, stmtObj.LastParameterSetReceipts[2].Disposition);
                    Assert.Equal(OdbcParameterSetDisposition.Succeeded, stmtObj.LastParameterSetReceipts[3].Disposition);

                    // Now test a 3-set middle-key-violation inside manual transaction (AUTOCOMMIT_OFF), then explicit ROLLBACK!
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetConnectAttrW(hDbc, SQL_ATTR_AUTOCOMMIT, (void*)SQL_AUTOCOMMIT_OFF, 0));
                    ids[0] = 201;
                    ids[1] = 101; // collides with already-committed 101 -> 23000!
                    ids[2] = 203;
                    ops[2] = SQL_PARAM_PROCEED;
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_PARAMSET_SIZE, (void*)3, 0));
                    Assert.Equal(SQL_SUCCESS_WITH_INFO, Api.SQLExecute(hStmt));
                    Assert.Equal((nuint)3, *processed);
                    Assert.Equal(SQL_PARAM_SUCCESS, statuses[0]);
                    Assert.Equal(SQL_PARAM_ERROR, statuses[1]);
                    Assert.Equal(SQL_PARAM_SUCCESS, statuses[2]);
                    Assert.Equal((nint)2, ReadDiagRowCount(hStmt));

                    // Roll back manual transaction -> 201 & 203 disappear while autocommit 100, 101, 103 remain!
                    Assert.Equal(SQL_SUCCESS, Api.SQLEndTran(SQL_HANDLE_DBC, hDbc, SQL_ROLLBACK));
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetConnectAttrW(hDbc, SQL_ATTR_AUTOCOMMIT, (void*)SQL_AUTOCOMMIT_ON, 0));

                    // All-sets-fail returns SQL_ERROR with SQLRowCount == 0 (prepared statement stays Prepared).
                    ids[0] = 100;
                    ids[1] = 101;
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_PARAMSET_SIZE, (void*)2, 0));
                    Assert.Equal(SQL_ERROR, Api.SQLExecute(hStmt));
                    Assert.Equal((nuint)2, *processed);
                    Assert.Equal(SQL_PARAM_ERROR, statuses[0]);
                    Assert.Equal(SQL_PARAM_ERROR, statuses[1]);
                    Assert.Equal((nint)0, ReadDiagRowCount(hStmt));

                    AssertGuardsIntact(rawId, 4 * sizeof(int), guard);
                    AssertGuardsIntact(rawCode, 4 * 20, guard);
                    AssertGuardsIntact(rawInd, 4 * sizeof(nint), guard);
                    AssertGuardsIntact(rawOp, 4 * sizeof(ushort), guard);
                    AssertGuardsIntact(rawStatus, 4 * sizeof(ushort), guard);
                    AssertGuardsIntact(rawProc, sizeof(nuint), guard);
                }
                finally
                {
                    Marshal.FreeHGlobal(rawId);
                    Marshal.FreeHGlobal(rawCode);
                    Marshal.FreeHGlobal(rawInd);
                    Marshal.FreeHGlobal(rawOp);
                    Marshal.FreeHGlobal(rawStatus);
                    Marshal.FreeHGlobal(rawProc);
                    CloseAll(hEnv, hDbc, hStmt);
                }

                // Independent reopen proves exact committed rows: 100, 101, 103 (count = 3, sum = 304).
                Assert.Equal(3, QueryScalarInt(dbPath, "SELECT COUNT(*) FROM ArrItems"));
                Assert.Equal(304, QueryScalarInt(dbPath, "SELECT SUM(ID) FROM ArrItems"));
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 3. T-PLAT-62: Data-at-Execution (SQL_DATA_AT_EXEC & SQL_LEN_DATA_AT_EXEC)
    //    on INSERT/UPDATE for Memo and 3+4=7-byte LongBinary + mid-DAE failure
    // -------------------------------------------------------------------------

    [Fact]
    public void DaeOnDml_TPlat62_memo_and_3plus4_longbinary_roundtrip_and_mid_failure_recovery_on_accdb_and_mdb()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-dae-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "dae.accdb", OleDbV2AccdbSha);
            string mdbPath = ExtractFixture(tempDir, "dae.mdb", OleDbV2MdbSha);

            string longMemo1 = new string('M', 320) + "—UnicodeΩ—" + new string('Z', 320);
            byte[] binaryWitness1 = [0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70]; // 3 + 4 = 7 bytes (II-14 §34)
            byte[] binaryWitness2 = [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFE, 0x01];
            ushort* wideBuf = stackalloc ushort[1024];
            byte* binBuf = stackalloc byte[16];

            foreach (string dbPath in new[] { accdbPath, mdbPath })
            {
                (nint hEnv, nint hDbc, nint hStmt) = OpenWritableStmt(dbPath);
                try
                {
                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "CREATE TABLE DaeDocs (ID LONG CONSTRAINT PK_DaeDocs PRIMARY KEY, Notes MEMO, Blob LONGBINARY)"));

                    // 1) INSERT via DAE with high-bit opaque tokens (never dereferenced!).
                    Assert.Equal(SQL_SUCCESS, PrepareSql(hStmt, "INSERT INTO DaeDocs (ID, Notes, Blob) VALUES (?, ?, ?)"));
                    int idVal = 1;
                    nint idInd = sizeof(int);
                    nint memoInd = SQL_DATA_AT_EXEC;
                    nint blobInd = SqlLenDataAtExec(7);
                    nint tokenMemo = unchecked((nint)0x1111_0000_0000_0001L);
                    nint tokenBlob = unchecked((nint)0x2222_0000_0000_0002L);

                    Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 1, SQL_PARAM_INPUT, SQL_C_SLONG, SQL_INTEGER, 10, 0, &idVal, sizeof(int), &idInd));
                    Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 2, SQL_PARAM_INPUT, SQL_C_WCHAR, SQL_WLONGVARCHAR, 0, 0, (void*)tokenMemo, 0, &memoInd));
                    Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 3, SQL_PARAM_INPUT, SQL_C_BINARY, SQL_LONGVARBINARY, 0, 0, (void*)tokenBlob, 0, &blobInd));

                    Assert.Equal(SQL_NEED_DATA, Api.SQLExecute(hStmt));
                    nint reqToken = 0;
                    Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt, &reqToken));
                    Assert.Equal(tokenMemo, reqToken);

                    // Send Memo in 3 SQLPutData pieces!
                    string part1 = longMemo1[..200];
                    string part2 = longMemo1[200..420];
                    string part3 = longMemo1[420..];
                    fixed (char* p1 = part1)
                    fixed (char* p2 = part2)
                    fixed (char* p3 = part3)
                    {
                        Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, p1, part1.Length * sizeof(ushort)));
                        Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, p2, part2.Length * sizeof(ushort)));
                        Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, p3, SQL_NTS));
                    }

                    Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt, &reqToken));
                    Assert.Equal(tokenBlob, reqToken);

                    // Send 7-byte LongBinary as 3 then 4 bytes!
                    fixed (byte* bPtr = binaryWitness1)
                    {
                        Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, bPtr, 3));
                        Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, bPtr + 3, 4));
                    }

                    Assert.Equal(SQL_SUCCESS, Api.SQLParamData(hStmt, &reqToken));
                    nint rowsAffected = -1;
                    Assert.Equal(SQL_SUCCESS, Api.SQLRowCount(hStmt, &rowsAffected));
                    Assert.Equal((nint)1, rowsAffected);

                    // 2) Failure mid-DAE inside manual transaction: prior accepted row MUST survive without replay!
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetConnectAttrW(hDbc, SQL_ATTR_AUTOCOMMIT, (void*)SQL_AUTOCOMMIT_OFF, 0));

                    // Insert row 2 cleanly inside manual txn.
                    idVal = 2;
                    Assert.Equal(SQL_NEED_DATA, Api.SQLExecute(hStmt));
                    Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt, &reqToken));
                    fixed (char* pOk = "accepted-in-txn")
                    {
                        Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, pOk, SQL_NTS));
                    }
                    Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt, &reqToken));
                    fixed (byte* b2 = binaryWitness2)
                    {
                        Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, b2, 3));
                        Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, b2 + 3, 4));
                    }
                    Assert.Equal(SQL_SUCCESS, Api.SQLParamData(hStmt, &reqToken));

                    // Start row 3 DAE declaring 7 bytes, send only 3 bytes -> SQLParamData fails 22001!
                    idVal = 3;
                    Assert.Equal(SQL_NEED_DATA, Api.SQLExecute(hStmt));
                    Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt, &reqToken));
                    fixed (char* pRow3 = "should-not-insert")
                    {
                        Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, pRow3, SQL_NTS));
                    }
                    Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt, &reqToken));
                    fixed (byte* bShort = binaryWitness2)
                    {
                        Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, bShort, 3)); // missing 4 bytes!
                    }
                    Assert.Equal(SQL_ERROR, Api.SQLParamData(hStmt, &reqToken));
                    Assert.Equal("22001", ReadDiagRec(SQL_HANDLE_STMT, hStmt).SqlState);

                    // Statement retired staging cleanly back to Prepared and is immediately reusable!
                    Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmtObj) && stmtObj is not null);
                    Assert.Null(stmtObj.ActiveDae);
                    Assert.Equal(OdbcStatementState.Prepared, stmtObj.State);

                    // Commit manual txn: row 2 persists, row 3 was never inserted!
                    Assert.Equal(SQL_SUCCESS, Api.SQLEndTran(SQL_HANDLE_DBC, hDbc, SQL_COMMIT));
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetConnectAttrW(hDbc, SQL_ATTR_AUTOCOMMIT, (void*)SQL_AUTOCOMMIT_ON, 0));

                    // 3) UPDATE via DAE on row 2 replacing LongBinary with binaryWitness1 and Notes with ANSI SQL_C_CHAR chunks.
                    Assert.Equal(SQL_SUCCESS, Api.SQLFreeStmt(hStmt, SQL_RESET_PARAMS));
                    Assert.Equal(SQL_SUCCESS, PrepareSql(hStmt, "UPDATE DaeDocs SET Notes = ?, Blob = ? WHERE ID = ?"));
                    nint updMemoInd = SQL_DATA_AT_EXEC;
                    nint updBlobInd = SqlLenDataAtExec(7);
                    idVal = 2;
                    Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 1, SQL_PARAM_INPUT, SQL_C_CHAR, SQL_LONGVARCHAR, 0, 0, (void*)tokenMemo, 0, &updMemoInd));
                    Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 2, SQL_PARAM_INPUT, SQL_C_BINARY, SQL_LONGVARBINARY, 0, 0, (void*)tokenBlob, 0, &updBlobInd));
                    Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 3, SQL_PARAM_INPUT, SQL_C_SLONG, SQL_INTEGER, 10, 0, &idVal, sizeof(int), &idInd));

                    Assert.Equal(SQL_NEED_DATA, Api.SQLExecute(hStmt));
                    Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt, &reqToken));
                    Assert.Equal(tokenMemo, reqToken);
                    byte[] ansi1 = "updated-"u8.ToArray();
                    byte[] ansi2 = "via-dae"u8.ToArray();
                    fixed (byte* a1 = ansi1)
                    fixed (byte* a2 = ansi2)
                    {
                        Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, a1, ansi1.Length));
                        Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, a2, ansi2.Length));
                    }
                    Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt, &reqToken));
                    Assert.Equal(tokenBlob, reqToken);
                    fixed (byte* bUpd = binaryWitness1)
                    {
                        Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, bUpd, 4));
                        Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, bUpd + 4, 3));
                    }
                    Assert.Equal(SQL_SUCCESS, Api.SQLParamData(hStmt, &reqToken));
                    Assert.Equal(SQL_SUCCESS, Api.SQLRowCount(hStmt, &rowsAffected));
                    Assert.Equal((nint)1, rowsAffected);
                }
                finally
                {
                    CloseAll(hEnv, hDbc, hStmt);
                }

                // Independent reopen & exact SQLGetData readback verifying Memo + LongBinary round-trip!
                (nint rEnv, nint rDbc, nint rStmt) = OpenWritableStmt(dbPath, readOnly: true);
                try
                {
                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(rStmt, "SELECT ID, Notes, Blob FROM DaeDocs ORDER BY ID"));

                    // Row 1
                    Assert.Equal(SQL_SUCCESS, Api.SQLFetch(rStmt));
                    int id1 = 0;
                    nint ind = 0;
                    Assert.Equal(SQL_SUCCESS, Api.SQLGetData(rStmt, 1, SQL_C_SLONG, &id1, sizeof(int), &ind));
                    Assert.Equal(1, id1);

                    Assert.Equal(SQL_SUCCESS, Api.SQLGetData(rStmt, 2, SQL_C_WCHAR, wideBuf, 2048, &ind));
                    Assert.Equal((nint)(longMemo1.Length * sizeof(ushort)), ind);
                    Assert.Equal(longMemo1, new string((char*)wideBuf, 0, (int)(ind / sizeof(ushort))));

                    Assert.Equal(SQL_SUCCESS, Api.SQLGetData(rStmt, 3, SQL_C_BINARY, binBuf, 16, &ind));
                    Assert.Equal((nint)7, ind);
                    Assert.Equal(binaryWitness1, new ReadOnlySpan<byte>(binBuf, 7).ToArray());

                    // Row 2 (updated via DAE)
                    Assert.Equal(SQL_SUCCESS, Api.SQLFetch(rStmt));
                    int id2 = 0;
                    Assert.Equal(SQL_SUCCESS, Api.SQLGetData(rStmt, 1, SQL_C_SLONG, &id2, sizeof(int), &ind));
                    Assert.Equal(2, id2);
                    Assert.Equal(SQL_SUCCESS, Api.SQLGetData(rStmt, 2, SQL_C_WCHAR, wideBuf, 2048, &ind));
                    Assert.Equal("updated-via-dae", new string((char*)wideBuf, 0, (int)(ind / sizeof(ushort))));
                    Assert.Equal(SQL_SUCCESS, Api.SQLGetData(rStmt, 3, SQL_C_BINARY, binBuf, 16, &ind));
                    Assert.Equal((nint)7, ind);
                    Assert.Equal(binaryWitness1, new ReadOnlySpan<byte>(binBuf, 7).ToArray());

                    // No row 3!
                    Assert.Equal(SQL_NO_DATA, Api.SQLFetch(rStmt));
                }
                finally
                {
                    CloseAll(rEnv, rDbc, rStmt);
                }
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 4. T-PLAT-64: Manual transactions, READ COMMITTED visibility, SQL_CB_CLOSE,
    //    OFF->ON implicit commit, SQLDisconnect 25000, isolation negotiation
    // -------------------------------------------------------------------------

    [Fact]
    public void Transactions_TPlat64_autocommit_manual_commit_rollback_cursor_cb_close_and_isolation_on_accdb_and_mdb()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-txn-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "txn.accdb", OleDbV2AccdbSha);
            string mdbPath = ExtractFixture(tempDir, "txn.mdb", OleDbV2MdbSha);

            foreach (string dbPath in new[] { accdbPath, mdbPath })
            {
                nint hEnv = 0, hDbc1 = 0, hDbc2 = 0, hStmt1 = 0, hCursorStmt = 0, hStmt2 = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_ENV, SQL_NULL_HANDLE, &hEnv));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, (void*)SQL_OV_ODBC3_80, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DBC, hEnv, &hDbc1));
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DBC, hEnv, &hDbc2));
                try
                {
                    ConnectDbc(hDbc1, dbPath);
                    ConnectDbc(hDbc2, dbPath);
                    Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc1, &hStmt1));
                    Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc1, &hCursorStmt));
                    Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc2, &hStmt2));

                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt1, "CREATE TABLE TxnRows (ID LONG CONSTRAINT PK_TxnRows PRIMARY KEY, V LONG)"));
                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt1, "INSERT INTO TxnRows (ID, V) VALUES (1, 10)"));

                    // Enter manual transaction mode on connection 1.
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetConnectAttrW(hDbc1, SQL_ATTR_AUTOCOMMIT, (void*)SQL_AUTOCOMMIT_OFF, 0));
                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt1, "INSERT INTO TxnRows (ID, V) VALUES (2, 20)"));

                    // Connection 1 sees uncommitted row 2; Connection 2 (READ COMMITTED) sees only row 1!
                    Assert.Equal(2, QueryScalarIntOnStmt(hStmt1, "SELECT COUNT(*) FROM TxnRows"));
                    Assert.Equal(1, QueryScalarIntOnStmt(hStmt2, "SELECT COUNT(*) FROM TxnRows"));

                    // SQLDisconnect in active manual txn refuses 25000; changing isolation refuses HY011.
                    Assert.Equal(SQL_ERROR, Api.SQLDisconnect(hDbc1));
                    Assert.Equal("25000", ReadDiagRec(SQL_HANDLE_DBC, hDbc1).SqlState);
                    Assert.Equal(SQL_ERROR, Api.SQLSetConnectAttrW(hDbc1, SQL_ATTR_TXN_ISOLATION, (void*)SQL_TXN_READ_COMMITTED, 0));
                    Assert.Equal("HY011", ReadDiagRec(SQL_HANDLE_DBC, hDbc1).SqlState);

                    // Open a prepared cursor on hCursorStmt, then ROLLBACK -> cursor closed (SQL_CB_CLOSE) & prepared plan preserved!
                    Assert.Equal(SQL_SUCCESS, PrepareSql(hCursorStmt, "SELECT COUNT(*) FROM TxnRows"));
                    Assert.Equal(SQL_SUCCESS, Api.SQLExecute(hCursorStmt));
                    Assert.Equal(SQL_SUCCESS, Api.SQLEndTran(SQL_HANDLE_DBC, hDbc1, SQL_ROLLBACK));

                    Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_STMT, hCursorStmt, out OdbcStatementHandle? curObj) && curObj is not null);
                    Assert.Equal(OdbcStatementState.Prepared, curObj.State); // SQL_CB_CLOSE closed cursor but retained prepared plan!
                    Assert.Equal(SQL_ERROR, Api.SQLFetch(hCursorStmt));
                    Assert.Equal("HY010", ReadDiagRec(SQL_HANDLE_STMT, hCursorStmt).SqlState);

                    // Re-execute preserved prepared plan after rollback -> count is back to 1!
                    Assert.Equal(SQL_SUCCESS, Api.SQLExecute(hCursorStmt));
                    int countAfterRb = 0;
                    Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hCursorStmt));
                    Assert.Equal(SQL_SUCCESS, Api.SQLGetData(hCursorStmt, 1, SQL_C_SLONG, &countAfterRb, sizeof(int), null));
                    Assert.Equal(1, countAfterRb);

                    // Insert row 3 and COMMIT -> closes open cursor (SQL_CB_CLOSE) and makes row 3 visible on connection 2!
                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt1, "INSERT INTO TxnRows (ID, V) VALUES (3, 30)"));
                    Assert.Equal(SQL_SUCCESS, Api.SQLEndTran(SQL_HANDLE_DBC, hDbc1, SQL_COMMIT));
                    Assert.Equal(OdbcStatementState.Prepared, curObj.State);
                    Assert.Equal(2, QueryScalarIntOnStmt(hStmt2, "SELECT COUNT(*) FROM TxnRows"));

                    // Switching AUTOCOMMIT OFF -> ON while in active manual transaction implicitly commits!
                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt1, "INSERT INTO TxnRows (ID, V) VALUES (4, 40)"));
                    Assert.Equal(2, QueryScalarIntOnStmt(hStmt2, "SELECT COUNT(*) FROM TxnRows"));
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetConnectAttrW(hDbc1, SQL_ATTR_AUTOCOMMIT, (void*)SQL_AUTOCOMMIT_ON, 0));
                    Assert.Equal(3, QueryScalarIntOnStmt(hStmt2, "SELECT COUNT(*) FROM TxnRows"));
                }
                finally
                {
                    if (hStmt1 != 0) Api.SQLFreeHandle(SQL_HANDLE_STMT, hStmt1);
                    if (hCursorStmt != 0) Api.SQLFreeHandle(SQL_HANDLE_STMT, hCursorStmt);
                    if (hStmt2 != 0) Api.SQLFreeHandle(SQL_HANDLE_STMT, hStmt2);
                    if (hDbc1 != 0) { Api.SQLDisconnect(hDbc1); Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc1); }
                    if (hDbc2 != 0) { Api.SQLDisconnect(hDbc2); Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc2); }
                    if (hEnv != 0) Api.SQLFreeHandle(SQL_HANDLE_ENV, hEnv);
                }

                // Independent reopen verifies committed rows (1, 3, 4 -> count 3, sum V = 80).
                Assert.Equal(3, QueryScalarInt(dbPath, "SELECT COUNT(*) FROM TxnRows"));
                Assert.Equal(80, QueryScalarInt(dbPath, "SELECT SUM(V) FROM TxnRows"));
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 5. T-PLAT-64: Multi-connection SQLEndTran(ENV) mixed outcomes (no 2PC /
    //    no fabricated rollback), Unresolved state blocking Disconnect/Free/Replay,
    //    and W-05/resolution-live-rollback recovery!
    // -------------------------------------------------------------------------

    [Fact]
    public void EndTranEnv_TPlat64_multi_connection_partial_failure_no_2pc_and_live_rollback_recovery()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-envtran-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string db1Path = ExtractFixture(tempDir, "conn1.accdb", OleDbV2AccdbSha);
            string db2Path = ExtractFixture(tempDir, "conn2.mdb", OleDbV2MdbSha);

            nint hEnv = 0, hDbc1 = 0, hDbc2 = 0, hStmt1 = 0, hStmt2 = 0;
            Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_ENV, SQL_NULL_HANDLE, &hEnv));
            Assert.Equal(SQL_SUCCESS, Api.SQLSetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, (void*)SQL_OV_ODBC3_80, 0));
            Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DBC, hEnv, &hDbc1));
            Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DBC, hEnv, &hDbc2));

            try
            {
                ConnectDbc(hDbc1, db1Path);
                ConnectDbc(hDbc2, db2Path);
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc1, &hStmt1));
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc2, &hStmt2));

                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt1, "CREATE TABLE EnvT1 (ID LONG CONSTRAINT PK_EnvT1 PRIMARY KEY, Tag TEXT(20))"));
                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt2, "CREATE TABLE EnvT2 (ID LONG CONSTRAINT PK_EnvT2 PRIMARY KEY, Tag TEXT(20))"));
                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt2, "INSERT INTO EnvT2 (ID, Tag) VALUES (1, 'baseline')"));

                // Begin manual transactions on both connections.
                Assert.Equal(SQL_SUCCESS, Api.SQLSetConnectAttrW(hDbc1, SQL_ATTR_AUTOCOMMIT, (void*)SQL_AUTOCOMMIT_OFF, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetConnectAttrW(hDbc2, SQL_ATTR_AUTOCOMMIT, (void*)SQL_AUTOCOMMIT_OFF, 0));
                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt1, "INSERT INTO EnvT1 (ID, Tag) VALUES (10, 'committed-c1')"));
                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt2, "INSERT INTO EnvT2 (ID, Tag) VALUES (20, 'uncertain-c2')"));

                Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_ENV, hEnv, out OdbcEnvironmentHandle? envObj) && envObj is not null);
                Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_DBC, hDbc1, out OdbcConnectionHandle? dbc1Obj) && dbc1Obj is not null);
                Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_DBC, hDbc2, out OdbcConnectionHandle? dbc2Obj) && dbc2Obj is not null);

                // Inject a mid-write Uncertain transport fault on hDbc2's Publisher (after 1st native page write succeeds!).
                IPublicationTarget originalPub2 = dbc2Obj.Database!.Transactions.Publisher!;
                var faultingTarget = new FaultingPublicationTarget(originalPub2, failOnWriteNumber: 2);
                dbc2Obj.Database.Transactions.Publisher = faultingTarget;

                // Environment-level SQLEndTran(SQL_COMMIT): conn 1 commits cleanly, conn 2 hits UncertainOutcome -> SQL_ERROR!
                Assert.Equal(SQL_ERROR, Api.SQLEndTran(SQL_HANDLE_ENV, hEnv, SQL_COMMIT));

                // Verify per-connection receipts (NO 2PC, NO fabricated rollback of conn 1!).
                Assert.NotNull(envObj.LastEndTranReceipt);
                Assert.False(envObj.LastEndTranReceipt!.AllSucceeded);
                Assert.Equal(2, envObj.LastEndTranReceipt.Participants.Count);

                OdbcTransactionParticipantReceipt p1 = envObj.LastEndTranReceipt.Participants[0];
                OdbcTransactionParticipantReceipt p2 = envObj.LastEndTranReceipt.Participants[1];
                Assert.Equal(hDbc1, p1.ConnectionHandle);
                Assert.Equal(OdbcTransactionParticipantDisposition.Committed, p1.Disposition);
                Assert.False(p1.HadUnresolvedEffects);
                Assert.Equal(OdbcConnectionState.Connected, dbc1Obj.State);

                Assert.Equal(hDbc2, p2.ConnectionHandle);
                Assert.Equal(OdbcTransactionParticipantDisposition.UncertainOutcome, p2.Disposition);
                Assert.Equal("08007", p2.SqlState);
                Assert.True(p2.HadUnresolvedEffects);
                Assert.NotNull(p2.IsamReceipt);
                Assert.Equal(OdbcConnectionState.Unresolved, dbc2Obj.State);

                // Diagnostics posted on BOTH failing DBC (08007) AND ENV summary!
                Assert.Equal("08007", ReadDiagRec(SQL_HANDLE_DBC, hDbc2).SqlState);
                Assert.Equal("08007", ReadDiagRec(SQL_HANDLE_ENV, hEnv).SqlState);

                // While Unresolved: SQLDisconnect, SQLFreeHandle, SQLEndTran(COMMIT), and DML replay ALL refuse HY010!
                Assert.Equal(SQL_ERROR, Api.SQLDisconnect(hDbc2));
                Assert.Equal("HY010", ReadDiagRec(SQL_HANDLE_DBC, hDbc2).SqlState);
                Assert.Equal(SQL_ERROR, Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc2));
                Assert.Equal("HY010", ReadDiagRec(SQL_HANDLE_DBC, hDbc2).SqlState);
                Assert.Equal(SQL_ERROR, Api.SQLEndTran(SQL_HANDLE_DBC, hDbc2, SQL_COMMIT));
                Assert.Equal("HY010", ReadDiagRec(SQL_HANDLE_DBC, hDbc2).SqlState);
                Assert.Equal(SQL_ERROR, ExecDirectSql(hStmt2, "INSERT INTO EnvT2 (ID, Tag) VALUES (21, 'no-replay')"));
                Assert.Equal("HY010", ReadDiagRec(SQL_HANDLE_STMT, hStmt2).SqlState);

                // Clear the transport fault and drive W-05/resolution-live-rollback via SQLEndTran(SQL_ROLLBACK)!
                faultingTarget.ClearFault();
                Assert.Equal(SQL_SUCCESS, Api.SQLEndTran(SQL_HANDLE_DBC, hDbc2, SQL_ROLLBACK));
                Assert.Equal(OdbcConnectionState.Connected, dbc2Obj.State);
                Assert.Equal(OdbcTransactionParticipantDisposition.RolledBack, dbc2Obj.LastTransactionReceipt!.Disposition);
                Assert.False(dbc2Obj.LastTransactionReceipt.HadUnresolvedEffects);

                // Clean disconnect & free now succeed!
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_STMT, hStmt1)); hStmt1 = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_STMT, hStmt2)); hStmt2 = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLDisconnect(hDbc1));
                Assert.Equal(SQL_SUCCESS, Api.SQLDisconnect(hDbc2));
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc1)); hDbc1 = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc2)); hDbc2 = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_ENV, hEnv)); hEnv = 0;
            }
            finally
            {
                if (hStmt1 != 0) Api.SQLFreeHandle(SQL_HANDLE_STMT, hStmt1);
                if (hStmt2 != 0) Api.SQLFreeHandle(SQL_HANDLE_STMT, hStmt2);
                if (hDbc1 != 0) { Api.SQLDisconnect(hDbc1); Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc1); }
                if (hDbc2 != 0) OdbcDriver.AbandonUnresolvedConnectionForDispose(hDbc2);
                if (hEnv != 0) Api.SQLFreeHandle(SQL_HANDLE_ENV, hEnv);
            }

            // Independent reopen proves conn1 stayed committed (1 row) and conn2 cleanly rolled back to baseline (1 row)!
            Assert.Equal(1, QueryScalarInt(db1Path, "SELECT COUNT(*) FROM EnvT1"));
            Assert.Equal(10, QueryScalarInt(db1Path, "SELECT SUM(ID) FROM EnvT1"));
            Assert.Equal(1, QueryScalarInt(db2Path, "SELECT COUNT(*) FROM EnvT2"));
            Assert.Equal(1, QueryScalarInt(db2Path, "SELECT SUM(ID) FROM EnvT2"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 6. T-PLAT-63 / Figure F-181: Lock-free cross-thread SQLCancel &
    //    SQLCancelHandle races, NeedData/CursorOpen cancel, diagnostic lifetime,
    //    and SQLFreeHandle(STMT) refusal during SuspendedUnresolved retirement!
    // -------------------------------------------------------------------------

    [Fact]
    public void Cancel_TPlat63_FigureF181_all_five_rows_cross_thread_races_and_diagnostic_lifetime()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-cancel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string dbPath = ExtractFixture(tempDir, "cancel.accdb", OleDbV2AccdbSha);
            (nint hEnv, nint hDbc, nint hStmt) = OpenWritableStmt(dbPath);

            try
            {
                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "CREATE TABLE CancelT (ID LONG CONSTRAINT PK_CancelT PRIMARY KEY, Notes MEMO)"));
                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "INSERT INTO CancelT (ID, Notes) VALUES (1, 'seed')"));

                Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmtObj) && stmtObj is not null);
                Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_DBC, hDbc, out OdbcConnectionHandle? dbcObj) && dbcObj is not null);

                // --- F-181 Row 1 & Row 5: Cross-thread cancel BEFORE execution completes + SQLFreeHandle during retirement! ---
                using ManualResetEventSlim enteredExecute = new(false);
                using ManualResetEventSlim allowExecuteResume = new(false);
                using ManualResetEventSlim enteredRetiring = new(false);
                using ManualResetEventSlim allowRetireFinish = new(false);

                stmtObj.ExecutionHook = (stage, _) =>
                {
                    if (stage == OdbcExecutionStage.BeforeExecute)
                    {
                        enteredExecute.Set();
                        allowExecuteResume.Wait(TimeSpan.FromSeconds(10));
                    }
                    else if (stage == OdbcExecutionStage.DuringRetiring)
                    {
                        enteredRetiring.Set();
                        allowRetireFinish.Wait(TimeSpan.FromSeconds(10));
                    }
                };

                Assert.Equal(SQL_SUCCESS, PrepareSql(hStmt, "INSERT INTO CancelT (ID, Notes) VALUES (2, 'should-cancel')"));

                short execRc = 999;
                Thread execThread = new(() =>
                {
                    execRc = Api.SQLExecute(hStmt);
                })
                { IsBackground = true };
                execThread.Start();

                Assert.True(enteredExecute.Wait(TimeSpan.FromSeconds(10)));

                // Thread 2 cancels lock-free without blocking on Thread 1 and without clearing Thread 1's diagnostics!
                Assert.Equal(SQL_SUCCESS, Api.SQLCancel(hStmt));
                Assert.NotNull(stmtObj.LastCancelReceipt);
                Assert.Equal(OdbcCancelDisposition.SignaledInFlightOperation, stmtObj.LastCancelReceipt!.Disposition);
                Assert.False(stmtObj.LastCancelReceipt.ClearedTargetDiagnostics);

                // Let Thread 1 observe cancel and enter SuspendedUnresolved retirement.
                allowExecuteResume.Set();
                Assert.True(enteredRetiring.Wait(TimeSpan.FromSeconds(10)));

                // F-181 Row 5: SQLFreeHandle(STMT) and SQLDisconnect MUST refuse HY010 while operation is still retiring!
                Assert.Equal(SQL_ERROR, Api.SQLFreeHandle(SQL_HANDLE_STMT, hStmt));
                Assert.Equal("HY010", ReadDiagRec(SQL_HANDLE_STMT, hStmt).SqlState);
                Assert.Equal(SQL_ERROR, Api.SQLDisconnect(hDbc));
                Assert.Equal("HY010", ReadDiagRec(SQL_HANDLE_DBC, hDbc).SqlState);

                // Allow retirement to finish; Thread 1 posts HY008 and returns SQL_ERROR.
                allowRetireFinish.Set();
                Assert.True(execThread.Join(TimeSpan.FromSeconds(10)));
                Assert.Equal(SQL_ERROR, execRc);
                Assert.Equal("HY008", ReadDiagRec(SQL_HANDLE_STMT, hStmt).SqlState);
                Assert.Equal(OdbcStatementState.Prepared, stmtObj.State);
                Assert.False(stmtObj.HasActiveOperation);
                Assert.Equal(1, QueryScalarIntOnStmt(hStmt, "SELECT COUNT(*) FROM CancelT"));

                // --- F-181 Row 3: Genuine completion race where BOTH SQLCancel AND SQLExecute return SQL_SUCCESS! ---
                using ManualResetEventSlim enteredAfterCommit = new(false);
                using ManualResetEventSlim allowSettle = new(false);
                OdbcOperationCancellationOwner? racedOwner = null;

                stmtObj.ExecutionHook = (stage, owner) =>
                {
                    if (stage == OdbcExecutionStage.AfterCommitBeforeSettle)
                    {
                        racedOwner = owner;
                        enteredAfterCommit.Set();
                        allowSettle.Wait(TimeSpan.FromSeconds(10));
                    }
                };

                Assert.Equal(SQL_SUCCESS, PrepareSql(hStmt, "INSERT INTO CancelT (ID, Notes) VALUES (3, 'committed-in-race')"));

                short raceExecRc = 999;
                Thread raceThread = new(() =>
                {
                    raceExecRc = Api.SQLExecute(hStmt);
                })
                { IsBackground = true };
                raceThread.Start();

                Assert.True(enteredAfterCommit.Wait(TimeSpan.FromSeconds(10)));

                // Cancel via SQLCancelHandle(SQL_HANDLE_DBC, hDbc) right after commit!
                Assert.Equal(SQL_SUCCESS, Api.SQLCancelHandle(SQL_HANDLE_DBC, hDbc));
                Assert.NotNull(dbcObj.LastCancelReceipt);
                Assert.Equal(OdbcCancelDisposition.SignaledInFlightOperation, dbcObj.LastCancelReceipt!.Disposition);
                Assert.False(dbcObj.LastCancelReceipt.ClearedTargetDiagnostics);

                allowSettle.Set();
                Assert.True(raceThread.Join(TimeSpan.FromSeconds(10)));

                // Both SQLCancelHandle AND original SQLExecute returned SQL_SUCCESS!
                Assert.Equal(SQL_SUCCESS, raceExecRc);
                Assert.NotNull(racedOwner);
                Assert.True(racedOwner!.CancelRacedWithCompletion);
                Assert.Equal(OdbcOperationState.SettledCompleted, racedOwner.State);
                nint raceRows = -1;
                Assert.Equal(SQL_SUCCESS, Api.SQLRowCount(hStmt, &raceRows));
                Assert.Equal((nint)1, raceRows);

                stmtObj.ExecutionHook = null;

                // Row 3 genuinely survived in the database and subsequent calls on hStmt succeed cleanly!
                Assert.Equal(2, QueryScalarIntOnStmt(hStmt, "SELECT COUNT(*) FROM CancelT"));

                // --- NeedData cancellation via SQLCancelHandle(SQL_HANDLE_STMT, hStmt): retires staging cleanly! ---
                Assert.Equal(SQL_SUCCESS, PrepareSql(hStmt, "INSERT INTO CancelT (ID, Notes) VALUES (4, ?)"));
                nint daeInd = SQL_DATA_AT_EXEC;
                nint token = 0x4444;
                Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 1, SQL_PARAM_INPUT, SQL_C_WCHAR, SQL_WLONGVARCHAR, 0, 0, (void*)token, 0, &daeInd));
                Assert.Equal(SQL_NEED_DATA, Api.SQLExecute(hStmt));
                nint outTok = 0;
                Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt, &outTok));
                fixed (char* pPartial = "partial-never-inserted")
                {
                    Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, pPartial, 14));
                }

                Assert.Equal(SQL_SUCCESS, Api.SQLCancelHandle(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(OdbcCancelDisposition.CanceledNeedData, stmtObj.LastCancelReceipt!.Disposition);
                Assert.Null(stmtObj.ActiveDae);
                Assert.Equal(OdbcStatementState.Prepared, stmtObj.State);
                Assert.Equal(2, QueryScalarIntOnStmt(hStmt, "SELECT COUNT(*) FROM CancelT"));

                // --- CursorOpen cancellation via SQLCancel: acts like SQLCloseCursor, preserving prepared plan! ---
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeStmt(hStmt, SQL_RESET_PARAMS));
                Assert.Equal(SQL_SUCCESS, PrepareSql(hStmt, "SELECT ID FROM CancelT ORDER BY ID"));
                Assert.Equal(SQL_SUCCESS, Api.SQLExecute(hStmt));
                Assert.Equal(OdbcStatementState.CursorOpen, stmtObj.State);
                Assert.Equal(SQL_SUCCESS, Api.SQLCancel(hStmt));
                Assert.Equal(OdbcCancelDisposition.ClosedOpenCursor, stmtObj.LastCancelReceipt!.Disposition);
                Assert.Equal(OdbcStatementState.Prepared, stmtObj.State);
                Assert.Equal(SQL_ERROR, Api.SQLFetch(hStmt));
                Assert.Equal("HY010", ReadDiagRec(SQL_HANDLE_STMT, hStmt).SqlState);

                // Invalid handle type on SQLCancelHandle returns SQL_INVALID_HANDLE.
                Assert.Equal(SQL_INVALID_HANDLE, Api.SQLCancelHandle(SQL_HANDLE_ENV, hEnv));
                Assert.Equal(SQL_INVALID_HANDLE, Api.SQLCancelHandle(SQL_HANDLE_STMT, 0));

                // Final free succeeds cleanly once all operations have settled (zero leaked handles).
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_STMT, hStmt));
                Assert.False(OdbcDriver.Handles.TryGet(SQL_HANDLE_STMT, hStmt, out _));
                hStmt = 0;
            }
            finally
            {
                CloseAll(hEnv, hDbc, hStmt);
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 7. Gate 4 Hardening Regressions (Findings #1–#8)
    // -------------------------------------------------------------------------

    [Fact]
    public void Gate4Hardening_manual_txn_ddl_overlay_cross_conn_ddl_unresolved_dae_and_active_op_guards()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-g4p2bs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string dbPath = ExtractFixture(tempDir, "g4.accdb", OleDbV2AccdbSha);

            // Finding 1: Manual-transaction CREATE TABLE -> INSERT -> ROLLBACK and COMMIT via overlay schema caches!
            {
                (nint rbEnv, nint rbDbc, nint rbStmt) = OpenWritableStmt(dbPath);
                try
                {
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetConnectAttrW(rbDbc, SQL_ATTR_AUTOCOMMIT, (void*)SQL_AUTOCOMMIT_OFF, 0));
                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(rbStmt, "CREATE TABLE TxnDdlRb (ID LONG CONSTRAINT PK_TxnDdlRb PRIMARY KEY, V LONG)"));
                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(rbStmt, "INSERT INTO TxnDdlRb (ID, V) VALUES (1, 99)"));
                    Assert.Equal(1, QueryScalarIntOnStmt(rbStmt, "SELECT COUNT(*) FROM TxnDdlRb"));
                    Assert.Equal(SQL_SUCCESS, Api.SQLEndTran(SQL_HANDLE_DBC, rbDbc, SQL_ROLLBACK));
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetConnectAttrW(rbDbc, SQL_ATTR_AUTOCOMMIT, (void*)SQL_AUTOCOMMIT_ON, 0));
                    Assert.Equal(SQL_ERROR, ExecDirectSql(rbStmt, "SELECT COUNT(*) FROM TxnDdlRb"));
                    Assert.Equal("42S02", ReadDiagRec(SQL_HANDLE_STMT, rbStmt).SqlState);
                }
                finally
                {
                    CloseAll(rbEnv, rbDbc, rbStmt);
                }

                (nint okEnv, nint okDbc, nint okStmt) = OpenWritableStmt(dbPath);
                try
                {
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetConnectAttrW(okDbc, SQL_ATTR_AUTOCOMMIT, (void*)SQL_AUTOCOMMIT_OFF, 0));
                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(okStmt, "CREATE TABLE TxnDdlOk (ID LONG CONSTRAINT PK_TxnDdlOk PRIMARY KEY, Code TEXT(20))"));
                    Assert.Equal(SQL_SUCCESS, ExecDirectSql(okStmt, "INSERT INTO TxnDdlOk (ID, Code) VALUES (1, 'one')"));
                    Assert.Equal(SQL_SUCCESS, Api.SQLEndTran(SQL_HANDLE_DBC, okDbc, SQL_COMMIT));
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetConnectAttrW(okDbc, SQL_ATTR_AUTOCOMMIT, (void*)SQL_AUTOCOMMIT_ON, 0));
                }
                finally
                {
                    CloseAll(okEnv, okDbc, okStmt);
                }
            }

            // Findings 2–6: Cross-connection DDL schema reload, unresolved DAE block, active-op guards, backtick quoting!
            (nint hEnv, nint hDbc1, nint hStmt1) = OpenWritableStmt(dbPath);
            nint hDbc2 = 0, hStmt2 = 0, hStmt1b = 0;
            try
            {
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DBC, hEnv, &hDbc2));
                ConnectDbc(hDbc2, dbPath);
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc2, &hStmt2));
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc1, &hStmt1b));

                // Finding 2: Sibling connection caches EditContext for TxnDdlOk via INSERT, then conn 1 adds UNIQUE INDEX;
                // conn 2 MUST reload catalog + EditContext and enforce the new unique index (23000)!
                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt2, "INSERT INTO TxnDdlOk (ID, Code) VALUES (2, 'two')"));
                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt1, "CREATE UNIQUE INDEX IX_TxnDdlOk_Code ON TxnDdlOk (Code)"));
                Assert.Equal(SQL_ERROR, ExecDirectSql(hStmt2, "INSERT INTO TxnDdlOk (ID, Code) VALUES (3, 'two')"));
                Assert.Equal("23000", ReadDiagRec(SQL_HANDLE_STMT, hStmt2).SqlState);

                // Finding 4 & 5: While Thread 1 is in BeforeExecute on hStmt1, non-exec APIs refuse HY010 without
                // disposing TransientPlan, and BeforeExecute cancel resets SQL_DIAG_ROW_COUNT to 0 (not stale 1!).
                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt1, "INSERT INTO TxnDdlOk (ID, Code) VALUES (4, 'four')"));
                Assert.Equal((nint)1, ReadDiagRowCount(hStmt1));

                Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_STMT, hStmt1, out OdbcStatementHandle? stmt1Obj) && stmt1Obj is not null);
                using ManualResetEventSlim atBeforeExec = new(false);
                using ManualResetEventSlim releaseBeforeExec = new(false);
                stmt1Obj.ExecutionHook = (stage, _) =>
                {
                    if (stage == OdbcExecutionStage.BeforeExecute)
                    {
                        atBeforeExec.Set();
                        releaseBeforeExec.Wait(TimeSpan.FromSeconds(10));
                    }
                };

                short directRc = 999;
                Thread t = new(() =>
                {
                    directRc = ExecDirectSql(hStmt1, "INSERT INTO TxnDdlOk (ID, Code) VALUES (5, 'five')");
                })
                { IsBackground = true };
                t.Start();

                Assert.True(atBeforeExec.Wait(TimeSpan.FromSeconds(10)));
                Assert.Equal(SQL_ERROR, Api.SQLFreeStmt(hStmt1, SQL_CLOSE));
                Assert.Equal(SQL_ERROR, Api.SQLMoreResults(hStmt1));
                int dummyCol = 0;
                Assert.Equal(SQL_ERROR, Api.SQLBindCol(hStmt1, 1, SQL_C_SLONG, &dummyCol, sizeof(int), null));

                Assert.Equal(SQL_SUCCESS, Api.SQLCancel(hStmt1));
                releaseBeforeExec.Set();
                Assert.True(t.Join(TimeSpan.FromSeconds(10)));
                Assert.Equal(SQL_ERROR, directRc);
                Assert.Equal("HY008", ReadDiagRec(SQL_HANDLE_STMT, hStmt1).SqlState);
                Assert.Equal((nint)0, ReadDiagRowCount(hStmt1)); // Not stale 1!
                stmt1Obj.ExecutionHook = null;

                // Finding 6: Backtick-quoted identifiers (`col?name`, `INTO`) do not corrupt '?' or misclassify SELECT.
                OdbcPreprocessedSql preTick = OdbcSqlPreprocessor.Preprocess("SELECT `INTO`, `a?b` FROM TxnDdlOk WHERE ID = ?");
                Assert.Equal(OdbcStatementClassification.SelectQuery, preTick.Classification);
                Assert.Single(preTick.PositionalParameterNames);
                Assert.Contains("`a?b`", preTick.TranslatedSql, StringComparison.Ordinal);

                // Finding 3: Unresolved connection blocks pending DAE SQLPutData/SQLParamData on sibling statement!
                Assert.Equal(SQL_SUCCESS, PrepareSql(hStmt1b, "INSERT INTO TxnDdlOk (ID, Code) VALUES (6, ?)"));
                nint daeInd = SQL_DATA_AT_EXEC;
                Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt1b, 1, SQL_PARAM_INPUT, SQL_C_WCHAR, SQL_WVARCHAR, 20, 0, (void*)0x9999, 0, &daeInd));
                Assert.Equal(SQL_NEED_DATA, Api.SQLExecute(hStmt1b));
                nint tok = 0;
                Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt1b, &tok));

                Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_DBC, hDbc1, out OdbcConnectionHandle? dbc1Obj) && dbc1Obj is not null);
                Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_STMT, hStmt1b, out OdbcStatementHandle? stmt1bObj) && stmt1bObj is not null);
                dbc1Obj.State = OdbcConnectionState.Unresolved;

                fixed (char* pLate = "blocked")
                {
                    Assert.Equal(SQL_ERROR, Api.SQLPutData(hStmt1b, pLate, SQL_NTS));
                }
                Assert.Equal("HY010", ReadDiagRec(SQL_HANDLE_STMT, hStmt1b).SqlState);
                Assert.Null(stmt1bObj.ActiveDae);
                dbc1Obj.State = OdbcConnectionState.Connected;
            }
            finally
            {
                if (hStmt1b != 0) Api.SQLFreeHandle(SQL_HANDLE_STMT, hStmt1b);
                if (hStmt2 != 0) Api.SQLFreeHandle(SQL_HANDLE_STMT, hStmt2);
                if (hDbc2 != 0)
                {
                    Api.SQLEndTran(SQL_HANDLE_DBC, hDbc2, SQL_ROLLBACK);
                    if (Api.SQLDisconnect(hDbc2) != SQL_SUCCESS) OdbcDriver.AbandonUnresolvedConnectionForDispose(hDbc2);
                    else Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc2);
                }
                if (hStmt1 != 0) Api.SQLFreeHandle(SQL_HANDLE_STMT, hStmt1);
                if (hDbc1 != 0)
                {
                    Api.SQLEndTran(SQL_HANDLE_DBC, hDbc1, SQL_ROLLBACK);
                    if (Api.SQLDisconnect(hDbc1) != SQL_SUCCESS) OdbcDriver.AbandonUnresolvedConnectionForDispose(hDbc1);
                    else Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc1);
                }
                if (hEnv != 0) Api.SQLFreeHandle(SQL_HANDLE_ENV, hEnv);
            }

            // Independent reopen confirms TxnDdlOk persisted (rows 1, 2, 4 -> count 3) and TxnDdlRb was rolled back.
            Assert.Equal(3, QueryScalarInt(dbPath, "SELECT COUNT(*) FROM TxnDdlOk"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // Controlled IPublicationTarget fault wrapper for W-05/resolution-live-rollback
    // -------------------------------------------------------------------------

    private sealed class FaultingPublicationTarget(IPublicationTarget inner, int failOnWriteNumber) : IPublicationTarget
    {
        private int _writeCount;
        private volatile bool _faultArmed = true;

        public void ClearFault() => _faultArmed = false;

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure) =>
            inner.Writable(cache, pages, out failure) is { } file
                ? new FaultingPositionedFile(file, this)
                : null;

        public bool IsExclusiveSession(PageCache cache) => inner.IsExclusiveSession(cache);

        public bool IsSecondaryCommitSlot(PageCache cache) => inner.IsSecondaryCommitSlot(cache);

        private bool ShouldFailNextWrite()
        {
            if (!_faultArmed)
            {
                return false;
            }
            int next = Interlocked.Increment(ref _writeCount);
            return next >= failOnWriteNumber;
        }

        private sealed class FaultingPositionedFile(IPositionedFile innerFile, FaultingPublicationTarget owner) : IPositionedFile
        {
            public ulong Incarnation => innerFile.Incarnation;
            public FileIdentity Identity => innerFile.Identity;

            public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default) =>
                innerFile.ReadAt(offset, buffer, cancellation);

            public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
            {
                if (owner.ShouldFailNextWrite())
                {
                    ByteRange range = new(offset, (ulong)buffer.Length);
                    return new TransferReceipt
                    {
                        FileIncarnation = innerFile.Incarnation,
                        RequestId = 1,
                        RequestGeneration = 1,
                        Attempted = range,
                        Status = TransferStatus.Failed,
                        ProvenPrefixBytes = 0,
                        PossibleEffect = range,
                        NativeError = 5,
                    };
                }
                return innerFile.WriteAt(offset, buffer, cancellation);
            }

            public FileOperationResult Flush() => innerFile.Flush();
            public ulong GetExtent() => innerFile.GetExtent();
            public FileOperationResult SetExtent(ulong extent) => innerFile.SetExtent(extent);
            public void Dispose() => innerFile.Dispose();
        }
    }
}
