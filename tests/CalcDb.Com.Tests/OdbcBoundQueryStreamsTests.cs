using System.Runtime.InteropServices;
using CalcDb.Com.Odbc;
using CalcDb.Evidence;
using static CalcDb.Com.Odbc.OdbcAbiConstants;

namespace CalcDb.Com.Tests;

/// <summary>
/// Construction-slice tests for <c>W-L6/bound-query-streams</c> (<c>nn75</c>; II-14 §§31–34, F-178, F-179, F-180;
/// II-16 §§23–24; A-02 <c>R-ODBC-1</c>: <c>ODBC-ARRAY</c>, <c>ODBC-FETCH</c>, <c>ODBC-GETDATA</c>,
/// <c>ODBC-NEEDDATA</c>, <c>ODBC-DESC</c>; <c>T-PLAT-59..62</c>).
/// Exercises CalcDb's x64 ODBC 3.8 driver directly over frozen <c>.accdb</c> and Jet 4 <c>.mdb</c> fixtures
/// through shared <c>CalcDb.Sql</c>/<c>CalcDb.Isam</c>/<c>CalcDb.Catalog</c>/<c>CalcDb.Values</c> with <c>0xA5</c>
/// canary-guarded native buffers and zero DAO/ADO/OLE DB coupling.
/// </summary>
public sealed unsafe class OdbcBoundQueryStreamsTests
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

    private static (nint Env, nint Dbc, nint Stmt) OpenConnectedStmt(string dbPath)
    {
        nint hEnv = 0, hDbc = 0, hStmt = 0;
        Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_ENV, SQL_NULL_HANDLE, &hEnv));
        Assert.Equal(SQL_SUCCESS, Api.SQLSetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, (void*)SQL_OV_ODBC3_80, 0));
        Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DBC, hEnv, &hDbc));

        string connStr = $"Driver={{CalcDb ODBC Driver}};DBQ={{{dbPath}}};ReadOnly=1;";
        fixed (char* pIn = connStr)
        {
            ushort* pOut = stackalloc ushort[512];
            short outLen = 0;
            Assert.Equal(SQL_SUCCESS, Api.SQLDriverConnectW(hDbc, 0, (ushort*)pIn, (short)connStr.Length, pOut, 512, &outLen, SQL_DRIVER_NOPROMPT));
        }

        Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc, &hStmt));
        return (hEnv, hDbc, hStmt);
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

    private static string ReadDiagSqlState(short handleType, nint handle, short recNumber = 1)
    {
        ushort* state = stackalloc ushort[6];
        ushort* msg = stackalloc ushort[256];
        int nativeErr = 0;
        short msgLen = 0;
        short rc = Api.SQLGetDiagRecW(handleType, handle, recNumber, state, &nativeErr, msg, 256, &msgLen);
        Assert.True(rc is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO, $"Expected diag record {recNumber}, got rc={rc}.");
        return new string((char*)state, 0, 5);
    }

    private static (string SqlState, nint RowNumber, int ColumnNumber) ReadDiagCoordinates(nint hStmt, short recNumber = 1)
    {
        string state = ReadDiagSqlState(SQL_HANDLE_STMT, hStmt, recNumber);
        nint row = 0;
        int col = 0;
        Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, recNumber, SQL_DIAG_ROW_NUMBER, &row, 0, null));
        Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, recNumber, SQL_DIAG_COLUMN_NUMBER, &col, 0, null));
        return (state, row, col);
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

    private static void AssertRangeCanary(byte* ptr, int offset, int length)
    {
        for (int i = 0; i < length; i++)
        {
            Assert.Equal(Canary, ptr[offset + i]);
        }
    }

    // -------------------------------------------------------------------------
    // 1. Prepare / ExecDirect / Metadata / IRD / Binding / Honest Refusals
    // -------------------------------------------------------------------------

    [Fact]
    public void Prepare_metadata_IRD_shared_descriptors_and_honest_refusals_on_accdb_and_mdb()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-nn75-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "v2.accdb", OleDbV2AccdbSha);
            string mdbPath = ExtractFixture(tempDir, "v2.mdb", OleDbV2MdbSha);
            ushort* colName = stackalloc ushort[64];
            ushort* tinyName = stackalloc ushort[4];
            ushort* typeNameBuf = stackalloc ushort[32];

            foreach (string dbPath in new[] { accdbPath, mdbPath })
            {
                (nint hEnv, nint hDbc, nint hStmt) = OpenConnectedStmt(dbPath);
                try
                {
                    // Verify provenance stays honestly DirectDriverConstructedModel (not live odbc32.dll).
                    Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_DBC, hDbc, out OdbcConnectionHandle? dbcObj) && dbcObj is not null);
                    Assert.False(dbcObj.Identity.IsObservedDriverManager);
                    Assert.Equal(OdbcVerificationLane.DirectDriverConstructedModel, dbcObj.Identity.VerificationLane);

                    // Verify SQLGetFunctions advertises all implemented W-L6 exports and keeps unmodelled ones SQL_FALSE.
                    ushort sup = 0;
                    foreach (ushort fn in new ushort[]
                    {
                        SQL_API_SQLPREPARE, SQL_API_SQLEXECDIRECT, SQL_API_SQLEXECUTE,
                        SQL_API_SQLBINDCOL, SQL_API_SQLBINDPARAMETER, SQL_API_SQLNUMRESULTCOLS,
                        SQL_API_SQLDESCRIBECOL, SQL_API_SQLCOLATTRIBUTE, SQL_API_SQLNUMPARAMS,
                        SQL_API_SQLDESCRIBEPARAM, SQL_API_SQLROWCOUNT, SQL_API_SQLFETCH,
                        SQL_API_SQLFETCHSCROLL, SQL_API_SQLGETDATA, SQL_API_SQLPARAMDATA,
                        SQL_API_SQLPUTDATA, SQL_API_SQLMORERESULTS,
                        SQL_API_SQLENDTRAN, SQL_API_SQLCANCEL, SQL_API_SQLCANCELHANDLE,
                    })
                    {
                        Assert.Equal(SQL_SUCCESS, Api.SQLGetFunctions(hDbc, fn, &sup));
                        Assert.Equal((ushort)SQL_TRUE, sup);
                    }
                    foreach (ushort fn in new ushort[]
                    {
                        SQL_API_SQLSETPOS, SQL_API_SQLTABLES, SQL_API_SQLCOLUMNS, SQL_API_SQLSTATISTICS,
                        SQL_API_SQLGETTYPEINFO, SQL_API_SQLSPECIALCOLUMNS, SQL_API_SQLPROCEDURES, SQL_API_SQLPROCEDURECOLUMNS,
                    })
                    {
                        Assert.Equal(SQL_SUCCESS, Api.SQLGetFunctions(hDbc, fn, &sup));
                        Assert.Equal((ushort)SQL_TRUE, sup);
                    }
                    foreach (ushort unmodelledFn in new ushort[]
                    {
                        SQL_API_SQLPRIMARYKEYS, SQL_API_SQLFOREIGNKEYS, SQL_API_SQLBULKOPERATIONS,
                    })
                    {
                        Assert.Equal(SQL_SUCCESS, Api.SQLGetFunctions(hDbc, unmodelledFn, &sup));
                        Assert.Equal((ushort)SQL_FALSE, sup);
                    }

                    // Honest read-only refusals for DML/DDL on a ReadOnly=1 connection (p2bs).
                    Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmtObj) && stmtObj is not null);
                    foreach (string dml in new[]
                    {
                        "INSERT INTO Items (Code) VALUES ('x')",
                        "UPDATE Items SET L = 9",
                        "DELETE FROM Items WHERE ID = 1",
                        "CREATE TABLE T1 (ID LONG)",
                        "DROP TABLE Items",
                        "SELECT * INTO NewItems FROM Items",
                    })
                    {
                        Assert.Equal(SQL_ERROR, PrepareSql(hStmt, dml));
                        Assert.Equal("42000", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                        Assert.Equal("NotModelled.OdbcReadOnlyMutation", stmtObj.LastRefusalReason);
                        Assert.Equal(OdbcStatementState.Allocated, stmtObj.State);
                    }

                    // SQL_PARAM_OUTPUT refuses HYC00 (native 106); SQL_PARAM_INPUT_OUTPUT is admitted per sealed r-odbc-1-dm/odbc-fetch-array-getdata-needdata-accdb.
                    int dummyVal = 0;
                    Assert.Equal(SQL_ERROR, Api.SQLBindParameter(hStmt, 1, SQL_PARAM_OUTPUT, SQL_C_SLONG, SQL_INTEGER, 10, 0, &dummyVal, 0, null));
                    Assert.Equal("HYC00", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                    Assert.Null(stmtObj.LastRefusalReason);
                    Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 1, SQL_PARAM_INPUT_OUTPUT, SQL_C_SLONG, SQL_INTEGER, 10, 0, &dummyVal, 0, null));
                    Assert.Equal(SQL_SUCCESS, Api.SQLFreeStmt(hStmt, SQL_RESET_PARAMS));

                    // Prepare parameterized SELECT with '?' inside literals ignored properly.
                    string sql = "SELECT ID, Code, L, Txt, '?' AS LiteralQ FROM Items WHERE L >= ? AND Code <> '?' ORDER BY ID";
                    Assert.Equal(SQL_SUCCESS, PrepareSql(hStmt, sql));
                    Assert.Equal(OdbcStatementState.Prepared, stmtObj.State);

                    short numCols = 0;
                    Assert.Equal(SQL_SUCCESS, Api.SQLNumResultCols(hStmt, &numCols));
                    Assert.Equal((short)5, numCols);

                    short numParams = 0;
                    Assert.Equal(SQL_SUCCESS, Api.SQLNumParams(hStmt, &numParams));
                    Assert.Equal((short)1, numParams);

                    short pType = 0, pScale = 0, pNull = 0;
                    nuint pSize = 0;
                    Assert.Equal(SQL_SUCCESS, Api.SQLDescribeParam(hStmt, 1, &pType, &pSize, &pScale, &pNull));
                    Assert.Equal(SQL_WVARCHAR, pType);
                    Assert.Equal(SQL_NULLABLE_UNKNOWN, pNull);

                    // Verify SQLDescribeColW + truncation (01004) + SQLColAttributeW (8-byte SQLLEN numeric + byte-unit string).
                    short nameLen = 0, colType = 0, colScale = 0, colNull = 0;
                    nuint colSize = 0;
                    Assert.Equal(SQL_SUCCESS, Api.SQLDescribeColW(hStmt, 1, colName, 64, &nameLen, &colType, &colSize, &colScale, &colNull));
                    Assert.Equal("ID", new string((char*)colName, 0, nameLen));
                    Assert.Equal(SQL_INTEGER, colType);
                    Assert.Equal(SQL_NO_NULLS, colNull);

                    // Name truncation on column 5 ("LiteralQ" into 4-char buffer -> "Lit" + NUL, full len = 8).
                    Assert.Equal(SQL_SUCCESS_WITH_INFO, Api.SQLDescribeColW(hStmt, 5, tinyName, 4, &nameLen, &colType, &colSize, &colScale, &colNull));
                    Assert.Equal("Lit", new string((char*)tinyName));
                    Assert.Equal((short)8, nameLen);
                    Assert.Equal("01004", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));

                    nint updatable = -1;
                    Assert.Equal(SQL_SUCCESS, Api.SQLColAttributeW(hStmt, 1, (ushort)SQL_DESC_UPDATABLE, null, 0, null, &updatable));
                    Assert.Equal((nint)SQL_ATTR_READONLY, updatable);

                    nint autoUnique = -1;
                    Assert.Equal(SQL_SUCCESS, Api.SQLColAttributeW(hStmt, 1, (ushort)SQL_DESC_AUTO_UNIQUE_VALUE, null, 0, null, &autoUnique));
                    Assert.Equal((nint)SQL_TRUE, autoUnique);

                    short typeNameBytes = 0;
                    Assert.Equal(SQL_SUCCESS, Api.SQLColAttributeW(hStmt, 1, (ushort)SQL_DESC_TYPE_NAME, typeNameBuf, 64, &typeNameBytes, null));
                    Assert.Equal("COUNTER", new string((char*)typeNameBuf, 0, typeNameBytes / 2));

                    // Execute prepared query, verify SQLRowCount == -1 for SELECT, and verify 24000 when re-executing with open cursor.
                    int minL = 1;
                    nint indL = 4;
                    Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 1, SQL_PARAM_INPUT, SQL_C_SLONG, SQL_INTEGER, 10, 0, &minL, 0, &indL));
                    Assert.Equal(SQL_SUCCESS, Api.SQLExecute(hStmt));
                    Assert.Equal(OdbcStatementState.CursorOpen, stmtObj.State);

                    nint rowCount = 999;
                    Assert.Equal(SQL_SUCCESS, Api.SQLRowCount(hStmt, &rowCount));
                    Assert.Equal((nint)(-1), rowCount);

                    Assert.Equal(SQL_ERROR, Api.SQLExecute(hStmt));
                    Assert.Equal("24000", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));

                    // Bind col 1, fetch first row, rebind mid-fetch to a second variable, verify rebinding takes effect on NEXT fetch!
                    int id1 = 0, id2 = 0;
                    nint idInd1 = 0, idInd2 = 0;
                    Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 1, SQL_C_SLONG, &id1, 0, &idInd1));
                    Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt));
                    Assert.Equal(1, id1);
                    Assert.Equal((nint)4, idInd1);

                    Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 1, SQL_C_SLONG, &id2, 0, &idInd2));
                    Assert.Equal(1, id1); // Rebinding does not retroactively clobber id1.
                    Assert.Equal(0, id2);
                    Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt));
                    Assert.Equal(4, id2); // Row 4 has L = 2147483647 >= 1.

                    // Unbind column 1 via (null, null) and verify ARD SQL_DESC_COUNT shrinks to 0.
                    Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 1, SQL_C_SLONG, null, 0, null));
                    nint hArd = 0;
                    Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt, SQL_ATTR_APP_ROW_DESC, &hArd, sizeof(nint), null));
                    short ardCount = -1;
                    Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(hArd, 0, SQL_DESC_COUNT, &ardCount, 0, null));
                    Assert.Equal((short)0, ardCount);

                    // Close cursor returns to Prepared state; re-execute works cleanly!
                    Assert.Equal(SQL_SUCCESS, Api.SQLCloseCursor(hStmt));
                    Assert.Equal(OdbcStatementState.Prepared, stmtObj.State);

                    minL = 0;
                    Assert.Equal(SQL_SUCCESS, Api.SQLExecute(hStmt));
                    Assert.Equal(OdbcStatementState.CursorOpen, stmtObj.State);
                    Assert.Equal(SQL_SUCCESS, Api.SQLCloseCursor(hStmt));
                }
                finally
                {
                    CloseAll(hEnv, hDbc, hStmt);
                }
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 2. Shared Explicit ARD Across Two Statements (ODBC-DESC)
    // -------------------------------------------------------------------------

    [Fact]
    public void OdbcDesc_explicit_shared_ARD_reflects_edits_on_next_fetch_across_statements()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-desc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "v2.accdb", OleDbV2AccdbSha);
            (nint hEnv, nint hDbc, nint hStmt1) = OpenConnectedStmt(accdbPath);
            nint hStmt2 = 0, hSharedArd = 0;
            try
            {
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc, &hStmt2));
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DESC, hDbc, &hSharedArd));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt1, SQL_ATTR_APP_ROW_DESC, (void*)hSharedArd, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt2, SQL_ATTR_APP_ROW_DESC, (void*)hSharedArd, 0));

                int valA = -1, valB = -1;
                nint indA = 0, indB = 0;
                // Bind via stmt1 -> mutates hSharedArd -> visible to stmt2!
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt1, 1, SQL_C_SLONG, &valA, 0, &indA));

                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt1, "SELECT ID FROM Items WHERE Code = 'a1'"));
                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt2, "SELECT ID FROM Items WHERE Code = 'b4'"));

                Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt1));
                Assert.Equal(1, valA);

                // Edit shared ARD directly via SQLSetDescFieldW to point to valB; stmt2 observes the new binding on its next fetch!
                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescFieldW(hSharedArd, 1, SQL_DESC_DATA_PTR, &valB, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescFieldW(hSharedArd, 1, SQL_DESC_INDICATOR_PTR, &indB, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescFieldW(hSharedArd, 1, SQL_DESC_OCTET_LENGTH_PTR, &indB, 0));

                Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt2));
                Assert.Equal(4, valB);
                Assert.Equal((nint)4, indB);
            }
            finally
            {
                if (hStmt2 != 0) Api.SQLFreeHandle(SQL_HANDLE_STMT, hStmt2);
                if (hSharedArd != 0) Api.SQLFreeHandle(SQL_HANDLE_DESC, hSharedArd);
                CloseAll(hEnv, hDbc, hStmt1);
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 3. T-PLAT-59: Row-Wise (Figure F-179 32-Byte Stride) & Column-Wise Arrays
    //    with Offsets, Null Indicators, Truncation, Canaries & Mixed Errors
    // -------------------------------------------------------------------------

    [Fact]
    public void TPlat59_rowwise_F179_stride32_null_8byte_indicator_truncation_and_canaries()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-f179-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "v2.accdb", OleDbV2AccdbSha);
            (nint hEnv, nint hDbc, nint hStmt) = OpenConnectedStmt(accdbPath);
            // Figure F-179 exact 32-byte row layout x 3 rows (row 0 = "A\u03A9" fits, row 1 = NULL -> 8-byte -1 at offset 56, row 2 = "alpha" truncates into 8-byte SQLWCHAR[4]!)
            const int stride = 32;
            const int rows = 3;
            const int guard = 16;
            byte* buf = AllocGuarded(stride * rows, guard, out nint rawBuf);
            ushort* statuses = (ushort*)AllocGuarded(rows * sizeof(ushort), guard, out nint rawStatuses);
            try
            {
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_ROW_BIND_TYPE, (void*)stride, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_ROW_ARRAY_SIZE, (void*)rows, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_ROW_STATUS_PTR, statuses, 0));
                nuint rowsFetched = 999;
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_ROWS_FETCHED_PTR, &rowsFetched, 0));

                // Row 0 layout: offset 0 = SQLINTEGER ID (4 B), offset 8 = SQLLEN id_ind (8 B),
                // offset 16 = SQLWCHAR text[4] (8 B), offset 24 = SQLLEN text_ind (8 B).
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 1, SQL_C_SLONG, buf + 0, 0, (nint*)(buf + 8)));
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 2, SQL_C_WCHAR, buf + 16, 8, (nint*)(buf + 24)));

                // Fetch 3 rows: ID 4 ("A\u03A9"), ID 2 (NULL Txt), ID 1 ("alpha" -> 5 chars = 10 bytes > 8-byte buffer -> 01004!).
                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt,
                    "SELECT ID, Txt FROM Items WHERE ID IN (4, 2, 1) ORDER BY IIf(ID=4, 1, IIf(ID=2, 2, 3))"));

                short rc = Api.SQLFetch(hStmt);
                Assert.Equal(SQL_SUCCESS_WITH_INFO, rc);
                Assert.Equal((nuint)3, rowsFetched);

                // Row 0 (offset 0): ID=4, id_ind=4, Txt="A\u03A9" = 41 00 A9 03 00 00, text_ind=4 (bytes).
                Assert.Equal(SQL_ROW_SUCCESS, statuses[0]);
                Assert.Equal(4, *(int*)(buf + 0));
                Assert.Equal((nint)4, *(nint*)(buf + 8));
                Assert.Equal((ushort)'A', *(ushort*)(buf + 16));
                Assert.Equal((ushort)'\u03A9', *(ushort*)(buf + 18));
                Assert.Equal((ushort)0, *(ushort*)(buf + 20));
                Assert.Equal(Canary, buf[22]); // Trailing unused 2 bytes untouched!
                Assert.Equal(Canary, buf[23]);
                Assert.Equal((nint)4, *(nint*)(buf + 24));

                // Row 1 (offset 32): ID=2, Txt=NULL -> 8-byte SQL_NULL_DATA (-1 = FF FF FF FF FF FF FF FF) at absolute offset 56!
                Assert.Equal(SQL_ROW_SUCCESS, statuses[1]);
                Assert.Equal(2, *(int*)(buf + 32));
                Assert.Equal((nint)4, *(nint*)(buf + 40));
                AssertRangeCanary(buf, 48, 8); // Text bytes untouched on Null!
                Assert.Equal(SQL_NULL_DATA, *(nint*)(buf + 56));
                for (int b = 0; b < 8; b++)
                {
                    Assert.Equal((byte)0xFF, buf[56 + b]);
                }

                // Row 2 (offset 64): ID=1, Txt="alpha" truncated into 8-byte buffer -> "alp\0", indicator = 10 bytes, SQL_ROW_SUCCESS_WITH_INFO!
                Assert.Equal(SQL_ROW_SUCCESS_WITH_INFO, statuses[2]);
                Assert.Equal(1, *(int*)(buf + 64));
                Assert.Equal("alp", new string((char*)(buf + 80)));
                Assert.Equal((nint)10, *(nint*)(buf + 88));

                // Verify diagnostic carries row 3, column 2, SQLSTATE 01004.
                (string state, nint diagRow, int diagCol) = ReadDiagCoordinates(hStmt, 1);
                Assert.Equal("01004", state);
                Assert.Equal((nint)3, diagRow);
                Assert.Equal(2, diagCol);

                // Verify padding bytes (offsets 4..7, 36..39, 68..71) and outer guards are completely untouched!
                AssertRangeCanary(buf, 4, 4);
                AssertRangeCanary(buf, 36, 4);
                AssertRangeCanary(buf, 68, 4);
                AssertGuardsIntact(rawBuf, stride * rows, guard);
                AssertGuardsIntact(rawStatuses, rows * sizeof(ushort), guard);
            }
            finally
            {
                Marshal.FreeHGlobal(rawBuf);
                Marshal.FreeHGlobal(rawStatuses);
                CloseAll(hEnv, hDbc, hStmt);
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TPlat59_columnwise_array_bind_offset_short_final_rowset_and_missing_null_indicator_22002()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-colwise-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "v2.accdb", OleDbV2AccdbSha);
            (nint hEnv, nint hDbc, nint hStmt) = OpenConnectedStmt(accdbPath);
            const int arraySize = 3;
            const int guard = 16;

            // Allocate 6-slot arrays so bindOffset shifts from slots [0..2] to slots [3..5] cleanly!
            int* ids = (int*)AllocGuarded(6 * sizeof(int), guard, out nint rawIds);
            nint* idInds = (nint*)AllocGuarded(6 * sizeof(nint), guard, out nint rawIdInds);
            int* lVals = (int*)AllocGuarded(6 * sizeof(int), guard, out nint rawLVals);
            ushort* statuses = (ushort*)AllocGuarded(arraySize * sizeof(ushort), guard, out nint rawStatuses);
            try
            {
                nint bindOffset = 0;
                nuint rowsFetched = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_ROW_BIND_TYPE, (void*)SQL_BIND_BY_COLUMN, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_ROW_ARRAY_SIZE, (void*)arraySize, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_ROW_BIND_OFFSET_PTR, &bindOffset, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_ROW_STATUS_PTR, statuses, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_ROWS_FETCHED_PTR, &rowsFetched, 0));

                // Bind col 1 (ID) with indicator, col 2 (L) WITHOUT indicator -> row 2 (L is NULL) triggers 22002!
                // Even with nonzero bindOffset later, null StrLen_or_IndPtr on col 2 MUST stay null (never shifted into bogus address)!
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 1, SQL_C_SLONG, ids, 0, idInds));
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 2, SQL_C_SLONG, lVals, 0, null));

                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "SELECT ID, L FROM Items ORDER BY ID"));

                // Batch 1 (offset 0): rows 1, 2 (L=NULL -> 22002 SQL_ROW_ERROR), 3 -> SQL_SUCCESS_WITH_INFO, rowsFetched=3!
                Assert.Equal(SQL_SUCCESS_WITH_INFO, Api.SQLFetch(hStmt));
                Assert.Equal((nuint)3, rowsFetched);
                Assert.Equal(SQL_ROW_SUCCESS, statuses[0]);
                Assert.Equal(SQL_ROW_ERROR, statuses[1]);
                Assert.Equal(SQL_ROW_SUCCESS, statuses[2]);
                Assert.Equal(1, ids[0]);
                Assert.Equal(1, lVals[0]);
                Assert.Equal(2, ids[1]);
                Assert.Equal(3, ids[2]);
                Assert.Equal(0, lVals[2]);

                (string state, nint diagRow, int diagCol) = ReadDiagCoordinates(hStmt, 1);
                Assert.Equal("22002", state);
                Assert.Equal((nint)2, diagRow);
                Assert.Equal(2, diagCol);

                // Batch 2 with nonzero positive bindOffset = 3 * sizeof(int) for int arrays — wait: for column-wise
                // bindOffset applies identically in bytes to both ids and idInds, so use offset = 3 * sizeof(nint) = 24 bytes
                // with larger allocation or test byte-offset shifting on an 8-byte aligned layout!
                // Here 3 * sizeof(int) = 12 bytes would misalign 8-byte idInds, so let's shift by 24 bytes (6 ints = 3 SQLLENs)
                // using a dedicated test right below; here shift by 8 bytes (2 ints = 1 SQLLEN)!
                bindOffset = 8; // shifts ids by +2 ints (indices 2..4), idInds by +1 SQLLEN (indices 1..3), lVals by +2 ints!
                // Items has 5 rows total -> Batch 2 fetches only 2 rows (rows 4 and 5) -> short final rowset!
                // Row 5 (c5) in r-oledb-odbc-v2-accdb has L = NULL (create-v2-accdb), so col 2 without indicator posts
                // 22002 (SQL_ROW_ERROR) on row 2 of the batch while row 1 succeeds -> SQL_SUCCESS_WITH_INFO,
                // slot index 2 in status array MUST be SQL_ROW_NOROW, and slot index 4 of ids MUST stay canary!
                new Span<byte>(ids + 2, 4 * sizeof(int)).Fill(Canary);
                new Span<byte>(lVals + 2, 4 * sizeof(int)).Fill(Canary);

                Assert.Equal(SQL_SUCCESS_WITH_INFO, Api.SQLFetch(hStmt));
                Assert.Equal((nuint)2, rowsFetched);
                Assert.Equal(SQL_ROW_SUCCESS, statuses[0]);
                Assert.Equal(SQL_ROW_ERROR, statuses[1]);
                Assert.Equal(SQL_ROW_NOROW, statuses[2]);

                Assert.Equal(4, ids[2]);
                Assert.Equal(2147483647, lVals[2]);
                Assert.Equal(5, ids[3]);
                AssertRangeCanary((byte*)(ids + 4), 0, sizeof(int)); // Trailing unrequested row slot untouched!
                AssertRangeCanary((byte*)(lVals + 4), 0, sizeof(int));

                // Next fetch after EOF returns SQL_NO_DATA without touching guards.
                Assert.Equal(SQL_NO_DATA, Api.SQLFetch(hStmt));

                AssertGuardsIntact(rawIds, 6 * sizeof(int), guard);
                AssertGuardsIntact(rawIdInds, 6 * sizeof(nint), guard);
                AssertGuardsIntact(rawLVals, 6 * sizeof(int), guard);
                AssertGuardsIntact(rawStatuses, arraySize * sizeof(ushort), guard);
            }
            finally
            {
                Marshal.FreeHGlobal(rawIds);
                Marshal.FreeHGlobal(rawIdInds);
                Marshal.FreeHGlobal(rawLVals);
                Marshal.FreeHGlobal(rawStatuses);
                CloseAll(hEnv, hDbc, hStmt);
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 4. All x64 C Types (including SQL_C_NUMERIC F-179 witness, Dates, GUID)
    //    & Scrollable vs Forward-Only SQLFetchScroll
    // -------------------------------------------------------------------------

    [Fact]
    public void Fetch_all_x64_C_types_numeric_witness_and_scrollable_vs_forward_only()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-types-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "v2.accdb", OleDbV2AccdbSha);
            (nint hEnv, nint hDbc, nint hStmt) = OpenConnectedStmt(accdbPath);
            try
            {
                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt,
                    "SELECT ID, Sh, Bt, Y, Sg, D, C, N, Dt, Txt, Bin, G, -12.34 AS WitnessNum FROM Items WHERE Code = 'a1'"));

                int cId = 0;
                short cSh = 0;
                byte cBt = 0, cY = 0;
                float cSg = 0;
                double cD = 0;
                SqlNumericStruct cCur = default, cDec = default, cWitness = default;
                SqlTimestampStruct cTs = default;
                byte* cAnsi = stackalloc byte[32];
                byte* cBin = stackalloc byte[16];
                Guid cGuid = Guid.Empty;
                nint* inds = stackalloc nint[13];

                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 1, SQL_C_SLONG, &cId, 0, &inds[0]));
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 2, SQL_C_SSHORT, &cSh, 0, &inds[1]));
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 3, SQL_C_UTINYINT, &cBt, 0, &inds[2]));
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 4, SQL_C_BIT, &cY, 0, &inds[3]));
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 5, SQL_C_FLOAT, &cSg, 0, &inds[4]));
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 6, SQL_C_DOUBLE, &cD, 0, &inds[5]));
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 7, SQL_C_NUMERIC, &cCur, 0, &inds[6]));
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 8, SQL_C_NUMERIC, &cDec, 0, &inds[7]));
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 9, SQL_C_TYPE_TIMESTAMP, &cTs, 0, &inds[8]));
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 10, SQL_C_CHAR, cAnsi, 32, &inds[9]));
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 11, SQL_C_BINARY, cBin, 16, &inds[10]));
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 12, SQL_C_GUID, &cGuid, 0, &inds[11]));
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 13, SQL_C_NUMERIC, &cWitness, 0, &inds[12]));

                Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt));
                Assert.Equal(1, cId);
                Assert.Equal((short)7, cSh);
                Assert.Equal((byte)200, cBt);
                Assert.Equal((byte)1, cY);
                Assert.Equal(1.5f, cSg);
                Assert.Equal(1.5, cD);
                Assert.Equal((nint)19, inds[6]);
                Assert.True(cCur.TryToDecimal(out decimal curDec) && curDec == 2.25m);
                // create-v2-accdb seq 44: f_N = "3.125" failed scaling on row 1, so Items.N is SQL_NULL_DATA on row 1.
                Assert.Equal(SQL_NULL_DATA, inds[7]);
                Assert.Equal((nint)16, inds[8]);
                Assert.Equal((short)2024, cTs.Year);
                Assert.Equal("alpha", Marshal.PtrToStringAnsi((nint)cAnsi));
                Assert.Equal((nint)5, inds[9]);
                Assert.Equal((nint)16, inds[10]); // BINARY(16) fixed-width zero-padded to 16 bytes in Jet/ACE.
                Assert.Equal(new byte[] { 0x00, 0x03, 0x06, 0x09, 0x0C, 0x0F, 0x12 }, new ReadOnlySpan<byte>(cBin, 7).ToArray());
                Assert.Equal(new Guid("00112233-4455-6677-8899-AABBCCDDEEFF"), cGuid);

                // II-14 §32 exact SQL_NUMERIC_STRUCT witness for -12.34: P=4, S=2, Sign=0, Val=D2 04...
                Assert.Equal((byte)4, cWitness.Precision);
                Assert.Equal((sbyte)2, cWitness.Scale);
                Assert.Equal((byte)0, cWitness.Sign);
                Assert.Equal((byte)0xD2, cWitness.Val[0]);
                Assert.Equal((byte)0x04, cWitness.Val[1]);

                // Forward-only cursor rejects non-NEXT scroll orientation with HY106.
                Assert.Equal(SQL_ERROR, Api.SQLFetchScroll(hStmt, SQL_FETCH_FIRST, 0));
                Assert.Equal("HY106", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(SQL_SUCCESS, Api.SQLCloseCursor(hStmt));

                // Scrollable static cursor over 32-row Seq table!
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeStmt(hStmt, SQL_UNBIND));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_CURSOR_TYPE, (void*)SQL_CURSOR_STATIC, 0));
                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "SELECT ID FROM Seq ORDER BY ID"));

                int seqN = 0;
                nint seqInd = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 1, SQL_C_SLONG, &seqN, 0, &seqInd));

                Assert.Equal(SQL_SUCCESS, Api.SQLFetchScroll(hStmt, SQL_FETCH_LAST, 0));
                Assert.Equal(32, seqN);
                Assert.Equal(SQL_SUCCESS, Api.SQLFetchScroll(hStmt, SQL_FETCH_PRIOR, 0));
                Assert.Equal(31, seqN);
                Assert.Equal(SQL_SUCCESS, Api.SQLFetchScroll(hStmt, SQL_FETCH_FIRST, 0));
                Assert.Equal(1, seqN);
                Assert.Equal(SQL_SUCCESS, Api.SQLFetchScroll(hStmt, SQL_FETCH_ABSOLUTE, 10));
                Assert.Equal(10, seqN);
                Assert.Equal(SQL_SUCCESS, Api.SQLFetchScroll(hStmt, SQL_FETCH_RELATIVE, -3));
                Assert.Equal(7, seqN);
                Assert.Equal(SQL_SUCCESS, Api.SQLFetchScroll(hStmt, SQL_FETCH_ABSOLUTE, -2));
                Assert.Equal(31, seqN);
                Assert.Equal(SQL_NO_DATA, Api.SQLFetchScroll(hStmt, SQL_FETCH_ABSOLUTE, 0));

                // SQL_FETCH_BOOKMARK refuses honestly with HYC00 + NotModelled.OdbcBookmarkFetch.
                Assert.Equal(SQL_ERROR, Api.SQLFetchScroll(hStmt, SQL_FETCH_BOOKMARK, 0));
                Assert.Equal("HYC00", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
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
    // 5. T-PLAT-60: Parameter Arrays (Ignored Set, Middle Error, SQLMoreResults)
    // -------------------------------------------------------------------------

    [Fact]
    public void TPlat60_parameter_arrays_with_ignored_set_middle_error_and_SQLMoreResults()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-paramarr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "v2.accdb", OleDbV2AccdbSha);
            (nint hEnv, nint hDbc, nint hStmt) = OpenConnectedStmt(accdbPath);

            // Row-wise parameter array: 4 sets of { SQLWCHAR text[16] (32 B), SQLLEN ind (8 B) } = 40-byte stride.
            const int paramStride = 40;
            const int setCount = 4;
            const int guard = 16;
            byte* paramBuf = AllocGuarded(paramStride * setCount, guard, out nint rawParamBuf);
            ushort* paramOps = (ushort*)AllocGuarded(setCount * sizeof(ushort), guard, out nint rawParamOps);
            ushort* paramStatus = (ushort*)AllocGuarded(setCount * sizeof(ushort), guard, out nint rawParamStatus);
            try
            {
                static void WriteParamText(byte* basePtr, int setIdx, string value)
                {
                    byte* slot = basePtr + (setIdx * paramStride);
                    char* dst = (char*)slot;
                    value.AsSpan().CopyTo(new Span<char>(dst, 16));
                    dst[value.Length] = '\0';
                    *(nint*)(slot + 32) = SQL_NTS;
                }

                WriteParamText(paramBuf, 0, "1");      // Set 0: valid -> ID=1 ("a1")
                WriteParamText(paramBuf, 1, "2");      // Set 1: IGNORED -> SQL_PARAM_UNUSED
                WriteParamText(paramBuf, 2, "badInt"); // Set 2: invalid cast to SQL_INTEGER -> SQL_PARAM_ERROR (22018)
                WriteParamText(paramBuf, 3, "4");      // Set 3: valid -> ID=4 ("b4")

                paramOps[0] = SQL_PARAM_PROCEED;
                paramOps[1] = SQL_PARAM_IGNORE;
                paramOps[2] = SQL_PARAM_PROCEED;
                paramOps[3] = SQL_PARAM_PROCEED;

                nuint paramsProcessed = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_PARAM_BIND_TYPE, (void*)paramStride, 0));
                // Sealed r-odbc-1-dm/odbc-txn-cancel-and-dml-accdb: ACEODBC refuses SQL_ATTR_PARAMSET_SIZE > 1 with HYC00 (native 106).
                Assert.Equal(SQL_ERROR, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_PARAMSET_SIZE, (void*)setCount, 0));
                Assert.Equal("HYC00", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_PARAMSET_SIZE, (void*)1, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_PARAM_OPERATION_PTR, paramOps, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_PARAM_STATUS_PTR, paramStatus, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_PARAMS_PROCESSED_PTR, &paramsProcessed, 0));

                Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(
                    hStmt, 1, SQL_PARAM_INPUT, SQL_C_WCHAR, SQL_INTEGER, 10, 0,
                    paramBuf, 32, (nint*)(paramBuf + 32)));

                Assert.Equal(SQL_SUCCESS, PrepareSql(hStmt, "SELECT Code FROM Items WHERE ID = ?"));

                // Set 0: valid ("1") -> SQL_SUCCESS, fetches "a1", SQLMoreResults -> SQL_NO_DATA.
                ushort* codeBuf = stackalloc ushort[16];
                nint codeInd = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 1, SQL_C_WCHAR, codeBuf, 32, &codeInd));
                Assert.Equal(SQL_SUCCESS, Api.SQLExecute(hStmt));
                Assert.Equal((nuint)1, paramsProcessed);
                Assert.Equal(SQL_PARAM_SUCCESS, paramStatus[0]);
                Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt));
                Assert.Equal("a1", new string((char*)codeBuf));
                Assert.Equal(SQL_NO_DATA, Api.SQLFetch(hStmt));
                Assert.Equal(SQL_NO_DATA, Api.SQLMoreResults(hStmt));

                // Ignored single set -> SQL_PARAM_UNUSED.
                paramOps[0] = SQL_PARAM_IGNORE;
                Assert.Equal(SQL_SUCCESS, Api.SQLExecute(hStmt));
                Assert.Equal((nuint)1, paramsProcessed);
                Assert.Equal(SQL_PARAM_UNUSED, paramStatus[0]);

                // Invalid cast ("badInt") -> SQL_ERROR / 22018 + SQL_PARAM_ERROR.
                paramOps[0] = SQL_PARAM_PROCEED;
                WriteParamText(paramBuf, 0, "badInt");
                Assert.Equal(SQL_ERROR, Api.SQLExecute(hStmt));
                Assert.Equal((nuint)1, paramsProcessed);
                Assert.Equal(SQL_PARAM_ERROR, paramStatus[0]);
                (string errState, nint errRow, int errCol) = ReadDiagCoordinates(hStmt, 1);
                Assert.Equal("22018", errState);
                Assert.Equal((nint)1, errRow);
                Assert.Equal(1, errCol);

                // Valid ("4") -> "b4".
                WriteParamText(paramBuf, 0, "4");
                Assert.Equal(SQL_SUCCESS, Api.SQLExecute(hStmt));
                Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt));
                Assert.Equal("b4", new string((char*)codeBuf));
                Assert.Equal(SQL_NO_DATA, Api.SQLFetch(hStmt));
                Assert.Equal(SQL_NO_DATA, Api.SQLMoreResults(hStmt));

                AssertGuardsIntact(rawParamBuf, paramStride * setCount, guard);
                AssertGuardsIntact(rawParamOps, setCount * sizeof(ushort), guard);
                AssertGuardsIntact(rawParamStatus, setCount * sizeof(ushort), guard);
            }
            finally
            {
                Marshal.FreeHGlobal(rawParamBuf);
                Marshal.FreeHGlobal(rawParamOps);
                Marshal.FreeHGlobal(rawParamStatus);
                CloseAll(hEnv, hDbc, hStmt);
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 6. T-PLAT-61: SQLGetData Streaming (10-Byte 3/3/3/1 Witness, WCHAR/CHAR
    //    Boundaries, Tiny/Odd Buffers, NULL, Fixed-Size, Any-Column/Order/Bound)
    // -------------------------------------------------------------------------

    [Fact]
    public void TPlat61_GetData_streaming_binary_10byte_witness_wchar_boundaries_null_and_extensions()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-getdata-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "v2.accdb", OleDbV2AccdbSha);
            (nint hEnv, nint hDbc, nint hStmt) = OpenConnectedStmt(accdbPath);
            const int guard = 16;
            byte* binChunk = AllocGuarded(3, guard, out nint rawBinChunk);
            byte* wcharChunk = AllocGuarded(6, guard, out nint rawWcharChunk);
            try
            {
                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "SELECT ID, B, M, Txt FROM Items WHERE ID IN (1, 2, 4) ORDER BY ID"));

                // Bind col 1 (ID) to also test SQL_GD_BOUND!
                int boundId = 0;
                nint boundIdInd = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 1, SQL_C_SLONG, &boundId, 0, &boundIdInd));

                // --- Row 1 (ID=1): B = 00 01 02 03 04 05 06 07 08 09 (exact II-14 §33 10-byte witness!) ---
                Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt));
                Assert.Equal(1, boundId);

                List<byte> assembled = [];
                nint[] expectedRemaining = [10, 7, 4, 1];
                int[] expectedChunkLens = [3, 3, 3, 1];
                for (int piece = 0; piece < 4; piece++)
                {
                    new Span<byte>(binChunk, 3).Fill(Canary);
                    nint rem = -999;
                    short rc = Api.SQLGetData(hStmt, 2, SQL_C_BINARY, binChunk, 3, &rem);
                    Assert.Equal(piece < 3 ? SQL_SUCCESS_WITH_INFO : SQL_SUCCESS, rc);
                    Assert.Equal(expectedRemaining[piece], rem);
                    if (piece < 3)
                    {
                        Assert.Equal("01004", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                    }
                    assembled.AddRange(new ReadOnlySpan<byte>(binChunk, expectedChunkLens[piece]).ToArray());
                    AssertGuardsIntact(rawBinChunk, 3, guard);
                }
                Assert.Equal(new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 }, assembled.ToArray());

                // Exhausted stream returns SQL_NO_DATA!
                nint exhaustedRem = 123;
                Assert.Equal(SQL_NO_DATA, Api.SQLGetData(hStmt, 2, SQL_C_BINARY, binChunk, 3, &exhaustedRem));

                // SQL_GD_ANY_ORDER + SQL_GD_ANY_COLUMN + SQL_GD_BOUND:
                // Read col 4 ("alpha") in 5-byte odd buffer (fits 1 UTF-16 char = 2 B + 2 B NUL = 4 B, byte 4 untouched!),
                // first verify tiny 1-byte buffer posts 01004 without touching buffer or advancing!
                new Span<byte>(wcharChunk, 6).Fill(Canary);
                nint tinyRem = 0;
                Assert.Equal(SQL_SUCCESS_WITH_INFO, Api.SQLGetData(hStmt, 4, SQL_C_WCHAR, wcharChunk, 1, &tinyRem));
                Assert.Equal((nint)10, tinyRem); // "alpha" = 5 chars = 10 bytes
                Assert.Equal("01004", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                AssertRangeCanary(wcharChunk, 0, 6); // Zero bytes written when buffer < 2!

                // Stream "alpha" in 5-byte odd buffer: 5 chunks of 1 char each (remaining 10, 8, 6, 4, 2)!
                string wideRebuilt = string.Empty;
                for (int i = 0; i < 5; i++)
                {
                    new Span<byte>(wcharChunk, 6).Fill(Canary);
                    nint wRem = 0;
                    short wRc = Api.SQLGetData(hStmt, 4, SQL_C_WCHAR, wcharChunk, 5, &wRem);
                    Assert.Equal(i < 4 ? SQL_SUCCESS_WITH_INFO : SQL_SUCCESS, wRc);
                    Assert.Equal((nint)(10 - (i * 2)), wRem);
                    wideRebuilt += new string((char*)wcharChunk);
                    Assert.Equal(Canary, wcharChunk[4]); // 5th byte untouched!
                    Assert.Equal(Canary, wcharChunk[5]);
                    AssertGuardsIntact(rawWcharChunk, 6, guard);
                }
                Assert.Equal("alpha", wideRebuilt);
                Assert.Equal(SQL_NO_DATA, Api.SQLGetData(hStmt, 4, SQL_C_WCHAR, wcharChunk, 6, &tinyRem));

                // Out-of-order read back to bound col 1 (fixed-size SQL_C_SLONG ignores BufferLength=0 per II-14 §33!).
                int lateId = 0;
                nint lateInd = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetData(hStmt, 1, SQL_C_SLONG, &lateId, 0, &lateInd));
                Assert.Equal(1, lateId);
                Assert.Equal((nint)4, lateInd);
                Assert.Equal(SQL_NO_DATA, Api.SQLGetData(hStmt, 1, SQL_C_SLONG, &lateId, 0, &lateInd));

                // --- Row 2 (ID=2): NULL values in B and Txt ---
                Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt));
                Assert.Equal(2, boundId);

                // Missing indicator ptr on NULL fails 22002.
                Assert.Equal(SQL_ERROR, Api.SQLGetData(hStmt, 2, SQL_C_BINARY, binChunk, 3, null));
                Assert.Equal("22002", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));

                // With indicator ptr: writes 8-byte SQL_NULL_DATA (-1), then SQL_NO_DATA on next call.
                nint nullInd = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetData(hStmt, 2, SQL_C_BINARY, binChunk, 3, &nullInd));
                Assert.Equal(SQL_NULL_DATA, nullInd);
                Assert.Equal(SQL_NO_DATA, Api.SQLGetData(hStmt, 2, SQL_C_BINARY, binChunk, 3, &nullInd));

                // --- Row 4 (ID=4): Long Memo (> 2000 chars) streamed in 256-byte SQL_C_CHAR chunks ---
                Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt));
                Assert.Equal(4, boundId);
                byte* memoBuf = stackalloc byte[256];
                int totalMemoBytes = 0;
                int chunks = 0;
                while (true)
                {
                    nint mRem = 0;
                    short mRc = Api.SQLGetData(hStmt, 3, SQL_C_CHAR, memoBuf, 256, &mRem);
                    if (mRc == SQL_NO_DATA) break;
                    Assert.True(mRc is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO);
                    int pieceLen = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(memoBuf).Length;
                    totalMemoBytes += pieceLen;
                    chunks++;
                    if (mRc == SQL_SUCCESS) break;
                }
                Assert.True(chunks > 5, $"Expected multi-chunk Memo stream, got {chunks} chunks.");
                Assert.True(totalMemoBytes > 1000);

                Assert.Equal(SQL_SUCCESS, Api.SQLCloseCursor(hStmt));

                // Block-rowset SQLGetData when RowArraySize > 1 (sealed r-odbc-1-dm/odbc-fetch-array-getdata-needdata-accdb):
                // reads row 1 of the current rowset before SQLSetPos, then row 2 after SQLSetPos(2, SQL_POSITION, SQL_LOCK_NO_CHANGE).
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeStmt(hStmt, SQL_UNBIND));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_ROW_ARRAY_SIZE, (void*)2, 0));
                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "SELECT ID FROM Items ORDER BY ID"));
                Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt));
                int blockVal = 0;
                nint blockInd = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetData(hStmt, 1, SQL_C_SLONG, &blockVal, 0, &blockInd));
                Assert.Equal(1, blockVal);
                Assert.Equal(SQL_SUCCESS, Api.SQLSetPos(hStmt, 2, SQL_POSITION, SQL_LOCK_NO_CHANGE));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetData(hStmt, 1, SQL_C_SLONG, &blockVal, 0, &blockInd));
                Assert.Equal(2, blockVal);
            }
            finally
            {
                Marshal.FreeHGlobal(rawBinChunk);
                Marshal.FreeHGlobal(rawWcharChunk);
                CloseAll(hEnv, hDbc, hStmt);
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 7. T-PLAT-62: Data-At-Execution (SQL_DATA_AT_EXEC, SQL_LEN_DATA_AT_EXEC,
    //    Opaque Tokens, 3+4 Byte Witness, Multi-Set Array DAE, Error Transitions)
    // -------------------------------------------------------------------------

    [Fact]
    public void TPlat62_data_at_execution_3plus4_witness_opaque_tokens_array_sets_and_error_transitions()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-dae-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "v2.accdb", OleDbV2AccdbSha);
            (nint hEnv, nint hDbc, nint hStmt) = OpenConnectedStmt(accdbPath);
            try
            {
                Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmtObj) && stmtObj is not null);

                // --- Part A: II-14 §34 3+4 byte witness with SQL_LEN_DATA_AT_EXEC(7) and non-pointer opaque token ---
                nint opaqueToken = 0x0000_0000_0000_BEEF; // NEVER a valid memory address — proves driver never dereferences!
                nint daeLenInd = SqlLenDataAtExec(7);      // -107 -> declared byte length = 7
                Assert.Equal((nint)(-107), daeLenInd);

                Assert.Equal(SQL_SUCCESS, PrepareSql(hStmt, "SELECT ? AS EchoBin"));
                Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(
                    hStmt, 1, SQL_PARAM_INPUT, SQL_C_BINARY, SQL_VARBINARY, 16, 0,
                    (void*)opaqueToken, 0, &daeLenInd));

                Assert.Equal(SQL_NEED_DATA, Api.SQLExecute(hStmt));
                Assert.Equal(OdbcStatementState.NeedData, stmtObj.State);

                // SQLPutData before SQLParamData -> HY010.
                byte* pDummy = stackalloc byte[3];
                Assert.Equal(SQL_ERROR, Api.SQLPutData(hStmt, pDummy, 3));
                Assert.Equal("HY010", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(OdbcStatementState.NeedData, stmtObj.State); // Still in NeedData!

                // Intervening SQLSetStmtAttrW during NeedData -> HY010 without dropping DAE state!
                Assert.Equal(SQL_ERROR, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_MAX_ROWS, (void*)10, 0));
                Assert.Equal("HY010", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(OdbcStatementState.NeedData, stmtObj.State);

                // First SQLParamData selects our opaque token.
                nint returnedToken = 0;
                Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt, &returnedToken));
                Assert.Equal(opaqueToken, returnedToken);

                // Supply 3 bytes, then 4 bytes = 7 bytes (exact II-14 §34 witness!).
                byte* piece1 = stackalloc byte[3] { 0x00, 0x03, 0x06 };
                byte* piece2 = stackalloc byte[4] { 0x09, 0x0C, 0x0F, 0x12 };
                Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, piece1, 3));
                Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, piece2, 4));

                // Final SQLParamData validates declared length 7, executes once, and opens cursor!
                Assert.Equal(SQL_SUCCESS, Api.SQLParamData(hStmt, &returnedToken));
                Assert.Equal(OdbcStatementState.CursorOpen, stmtObj.State);

                // Verify the exact 7-byte value returned!
                Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt));
                byte* outBin = stackalloc byte[16];
                nint outBinInd = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetData(hStmt, 1, SQL_C_BINARY, outBin, 16, &outBinInd));
                Assert.Equal((nint)7, outBinInd);
                Assert.Equal(new byte[] { 0x00, 0x03, 0x06, 0x09, 0x0C, 0x0F, 0x12 }, new ReadOnlySpan<byte>(outBin, 7).ToArray());
                Assert.Equal(SQL_SUCCESS, Api.SQLCloseCursor(hStmt));

                // --- Part B: Declared-length mismatch (too short: 3 of 7, and too long: 8 of 7) -> 22001, no execution, reusable! ---
                Assert.Equal(SQL_NEED_DATA, Api.SQLExecute(hStmt));
                Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt, &returnedToken));
                Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, piece1, 3));
                Assert.Equal(SQL_ERROR, Api.SQLParamData(hStmt, &returnedToken)); // Short: 3 != 7
                Assert.Equal("22001", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(OdbcStatementState.Prepared, stmtObj.State); // Cleanly retired and reusable!

                Assert.Equal(SQL_NEED_DATA, Api.SQLExecute(hStmt));
                Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt, &returnedToken));
                Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, piece2, 4));
                Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, piece2, 4)); // 8 bytes > 7
                Assert.Equal(SQL_ERROR, Api.SQLParamData(hStmt, &returnedToken));
                Assert.Equal("22001", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(OdbcStatementState.Prepared, stmtObj.State);

                // --- Part C: Concatenating SQL_NULL_DATA after data -> HY020; SQL_DEFAULT_PARAM -> 07S01; no PutData -> HY010 ---
                daeLenInd = SQL_DATA_AT_EXEC;
                Assert.Equal(SQL_NEED_DATA, Api.SQLExecute(hStmt));
                Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt, &returnedToken));
                Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, piece1, 3));
                Assert.Equal(SQL_ERROR, Api.SQLPutData(hStmt, null, SQL_NULL_DATA));
                Assert.Equal("HY020", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(OdbcStatementState.Prepared, stmtObj.State);

                // Calling SQLParamData immediately without SQLPutData -> HY010.
                Assert.Equal(SQL_NEED_DATA, Api.SQLExecute(hStmt));
                Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt, &returnedToken));
                Assert.Equal(SQL_ERROR, Api.SQLParamData(hStmt, &returnedToken));
                Assert.Equal("HY010", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(OdbcStatementState.Prepared, stmtObj.State);

                // SQL_DEFAULT_PARAM -> 07S01.
                Assert.Equal(SQL_NEED_DATA, Api.SQLExecute(hStmt));
                Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt, &returnedToken));
                Assert.Equal(SQL_ERROR, Api.SQLPutData(hStmt, null, SQL_DEFAULT_PARAM));
                Assert.Equal("07S01", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(OdbcStatementState.Prepared, stmtObj.State);

                // Zero-length binary piece (distinct from NULL!) succeeds!
                Assert.Equal(SQL_NEED_DATA, Api.SQLExecute(hStmt));
                Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt, &returnedToken));
                Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, piece1, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLParamData(hStmt, &returnedToken));
                Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetData(hStmt, 1, SQL_C_BINARY, outBin, 16, &outBinInd));
                Assert.Equal((nint)0, outBinInd);
                Assert.Equal(SQL_SUCCESS, Api.SQLCloseCursor(hStmt));

                // --- Part D: Pieced non-char/non-binary (SQL_C_SLONG) -> HY019 ---
                Assert.Equal(SQL_SUCCESS, PrepareSql(hStmt, "SELECT Code FROM Items WHERE ID = ?"));
                Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(
                    hStmt, 1, SQL_PARAM_INPUT, SQL_C_SLONG, SQL_INTEGER, 10, 0,
                    (void*)opaqueToken, 0, &daeLenInd));
                Assert.Equal(SQL_NEED_DATA, Api.SQLExecute(hStmt));
                Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt, &returnedToken));
                int intVal = 1;
                Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, &intVal, sizeof(int)));
                Assert.Equal(SQL_ERROR, Api.SQLPutData(hStmt, &intVal, sizeof(int))); // Second piece on fixed integer -> HY019!
                Assert.Equal("HY019", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(OdbcStatementState.Prepared, stmtObj.State);

                // --- Part E: PARAMSET_SIZE > 1 refuses HYC00 (106); single-set DAE piecewise concat + status/processed tracking ---
                nint* daeIndArr = stackalloc nint[2] { SQL_DATA_AT_EXEC, SQL_DATA_AT_EXEC };
                ushort* pStatuses = stackalloc ushort[2];
                nuint paramsProcessed = 0;

                Assert.Equal(SQL_SUCCESS, PrepareSql(hStmt, "SELECT ID FROM Items WHERE Code = ?"));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_PARAM_BIND_TYPE, (void*)SQL_PARAM_BIND_BY_COLUMN, 0));
                Assert.Equal(SQL_ERROR, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_PARAMSET_SIZE, (void*)2, 0));
                Assert.Equal("HYC00", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_PARAMSET_SIZE, (void*)1, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_PARAM_STATUS_PTR, pStatuses, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_PARAMS_PROCESSED_PTR, &paramsProcessed, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(
                    hStmt, 1, SQL_PARAM_INPUT, SQL_C_WCHAR, SQL_WVARCHAR, 10, 0,
                    (void*)opaqueToken, 20, daeIndArr));

                Assert.Equal(SQL_NEED_DATA, Api.SQLExecute(hStmt));

                // Supply "a" then "1" (concatenated wide pieces!) -> matches ID 1.
                Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt, &returnedToken));
                Assert.Equal(opaqueToken, returnedToken);
                Assert.Equal((nuint)1, paramsProcessed);
                fixed (char* pA = "a")
                fixed (char* p1 = "1")
                {
                    Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, pA, SQL_NTS));
                    Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, p1, SQL_NTS));
                }

                // Final SQLParamData executes the set!
                Assert.Equal(SQL_SUCCESS, Api.SQLParamData(hStmt, &returnedToken));
                Assert.Equal((nuint)1, paramsProcessed);
                Assert.Equal(SQL_PARAM_SUCCESS, pStatuses[0]);

                int resId = 0;
                nint resInd = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 1, SQL_C_SLONG, &resId, 0, &resInd));
                Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt));
                Assert.Equal(1, resId);
                Assert.Equal(SQL_NO_DATA, Api.SQLMoreResults(hStmt));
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
    // 8. Embedded NUL Preservation Control (II-14 §33: Binary vs Wide Character)
    // -------------------------------------------------------------------------

    [Fact]
    public void GetData_embedded_nul_preserved_in_binary_and_character_byte_length()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-nul-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "v2.accdb", OleDbV2AccdbSha);
            (nint hEnv, nint hDbc, nint hStmt) = OpenConnectedStmt(accdbPath);
            try
            {
                // Construct a string with an embedded NUL via Access Chr(0): "A" & Chr(0) & "B" (3 UTF-16 chars = 6 bytes).
                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "SELECT 'A' & Chr(0) & 'B' AS NulStr"));
                Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt));

                // Binary control reads all 6 exact UTF-16LE bytes including 00 00 in the middle!
                byte* binOut = stackalloc byte[16];
                nint binInd = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetData(hStmt, 1, SQL_C_BINARY, binOut, 16, &binInd));
                Assert.Equal((nint)6, binInd);
                Assert.Equal(new byte[] { (byte)'A', 0, 0, 0, (byte)'B', 0 }, new ReadOnlySpan<byte>(binOut, 6).ToArray());

                // Wide-character request preserves full 6-byte length and exact 3 code units + trailing NUL.
                // (Re-fetch on a fresh cursor since col 1 was exhausted above.)
                Assert.Equal(SQL_SUCCESS, Api.SQLCloseCursor(hStmt));
                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "SELECT 'A' & Chr(0) & 'B' AS NulStr"));
                Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt));
                ushort* wideOut = stackalloc ushort[8];
                nint wideInd = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetData(hStmt, 1, SQL_C_WCHAR, wideOut, 16, &wideInd));
                Assert.Equal((nint)6, wideInd);
                Assert.Equal((ushort)'A', wideOut[0]);
                Assert.Equal((ushort)0, wideOut[1]);
                Assert.Equal((ushort)'B', wideOut[2]);
                Assert.Equal((ushort)0, wideOut[3]);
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
    // 9. Gate 4 Hardening Regressions (Findings #1–#12)
    // -------------------------------------------------------------------------

    [Fact]
    public void Gate4Hardening_separate_desc_ptrs_highbit_DAE_token_text50_size_and_edge_cases()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-g4-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "v2.accdb", OleDbV2AccdbSha);
            (nint hEnv, nint hDbc, nint hStmt) = OpenConnectedStmt(accdbPath);
            try
            {
                Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmtObj) && stmtObj is not null);

                // Finding #3 & #12.4: TEXT(50) reports exact ColumnSize=50 / OctetLength=100 (not double-halved 25/50),
                // and MEMO reports OctetLength=2147483646.
                Assert.Equal(SQL_SUCCESS, PrepareSql(hStmt, "SELECT Txt, M FROM Items WHERE ID = 1"));
                nuint txtColSize = 0;
                nint txtOctetLen = 0, memoOctetLen = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLDescribeColW(hStmt, 1, null, 0, null, null, &txtColSize, null, null));
                Assert.Equal((nuint)50, txtColSize);
                Assert.Equal(SQL_SUCCESS, Api.SQLColAttributeW(hStmt, 1, (ushort)SQL_DESC_OCTET_LENGTH, null, 0, null, &txtOctetLen));
                Assert.Equal((nint)100, txtOctetLen);
                Assert.Equal(SQL_SUCCESS, Api.SQLColAttributeW(hStmt, 2, (ushort)SQL_DESC_OCTET_LENGTH, null, 0, null, &memoOctetLen));
                Assert.Equal((nint)2147483646, memoOctetLen);

                // Finding #4: PARAMETERS ...; SELECT * INTO ..., (SELECT * INTO ...), and comment with ';' in PARAMETERS
                // all classify as DML actions and refuse cleanly on ReadOnly=1 (42000 / NotModelled.OdbcReadOnlyMutation).
                foreach (string mutSql in new[]
                {
                    "PARAMETERS p Long; SELECT * INTO NewTbl FROM Items",
                    "(SELECT * INTO NewTbl FROM Items)",
                    "PARAMETERS /* ; */ p Long; INSERT INTO Items (Code) VALUES ('z')",
                })
                {
                    Assert.Equal(SQL_ERROR, PrepareSql(hStmt, mutSql));
                    Assert.Equal("42000", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                    Assert.Equal("NotModelled.OdbcReadOnlyMutation", stmtObj.LastRefusalReason);
                }

                // Finding #12.1: Mixing named PARAMETERS with positional '?' refuses honestly.
                Assert.Equal(SQL_ERROR, PrepareSql(hStmt, "PARAMETERS p1 LONG; SELECT ID FROM Items WHERE ID = p1 AND L = ?"));
                Assert.Equal("HYC00", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal("NotModelled.OdbcMixedNamedAndPositionalParameters", stmtObj.LastRefusalReason);

                // Finding #1 & #2 & #7: Separate APD SQL_DESC_INDICATOR_PTR (0 = non-null) and SQL_DESC_OCTET_LENGTH_PTR
                // (SQL_DATA_AT_EXEC), high-bit opaque token 0xDEADBEEFCAFEBABE, and fixed-size SQLPutData ignoring StrLen=0!
                nint highBitToken = unchecked((nint)0xDEAD_BEEF_CAFE_BABE);
                nint sepInd = 0; // non-null indicator
                nint sepLen = SQL_DATA_AT_EXEC;
                nint hApd = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt, SQL_ATTR_APP_PARAM_DESC, &hApd, sizeof(nint), null));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescRec(hApd, 1, SQL_C_SLONG, 0, 4, 0, 0, (void*)highBitToken, &sepLen, &sepInd));
                Assert.Equal(SQL_SUCCESS, PrepareSql(hStmt, "SELECT Code FROM Items WHERE ID = ?"));

                Assert.Equal(SQL_NEED_DATA, Api.SQLExecute(hStmt));
                nint gotToken = 0;
                Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt, &gotToken));
                Assert.Equal(highBitToken, gotToken);

                // Pass StrLen_or_Ind = 0 for fixed-size SQL_C_SLONG (ignored per ODBC 3.8!).
                int paramId = 4;
                Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, &paramId, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLParamData(hStmt, &gotToken));

                // Finding #6: Separate ARD SQL_DESC_OCTET_LENGTH_PTR and SQL_DESC_INDICATOR_PTR:
                // non-NULL fetch writes exact byte length into OctetLengthPtr and 0 into IndicatorPtr!
                nint hArd = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt, SQL_ATTR_APP_ROW_DESC, &hArd, sizeof(nint), null));
                ushort* outCode = stackalloc ushort[8];
                nint ardLen = -99, ardInd = -99;
                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescRec(hArd, 1, SQL_C_WCHAR, 0, 16, 0, 0, outCode, &ardLen, &ardInd));
                Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt));
                Assert.Equal("b4", new string((char*)outCode));
                Assert.Equal((nint)4, ardLen); // "b4" = 4 UTF-16 bytes
                Assert.Equal((nint)0, ardInd); // Separate indicator is 0 for non-NULL!
                Assert.Equal(SQL_SUCCESS, Api.SQLCloseCursor(hStmt));

                // Finding #5: SQLExecDirectW with failed DAE disposes TransientPlan, clears ImplicitIrd, returns to Allocated.
                nint shortDae = SqlLenDataAtExec(4);
                Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 1, SQL_PARAM_INPUT, SQL_C_BINARY, SQL_VARBINARY, 8, 0, (void*)highBitToken, 0, &shortDae));
                Assert.Equal(SQL_NEED_DATA, ExecDirectSql(hStmt, "SELECT ? AS B"));
                Assert.Equal(SQL_NEED_DATA, Api.SQLParamData(hStmt, &gotToken));
                byte b1 = 0x42;
                Assert.Equal(SQL_SUCCESS, Api.SQLPutData(hStmt, &b1, 1));
                Assert.Equal(SQL_ERROR, Api.SQLParamData(hStmt, &gotToken)); // 1 != 4 -> 22001
                Assert.Equal("22001", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(OdbcStatementState.Allocated, stmtObj.State);
                Assert.Null(stmtObj.TransientPlan);
                Assert.Equal((short)0, stmtObj.ImplicitIrd.Count);

                // Finding #8: WriteWideBytesBounded with 1-byte buffer on empty string returns 01004 (cannot fit 2-byte NUL).
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeStmt(hStmt, SQL_UNBIND));
                byte* oneByte = stackalloc byte[2] { Canary, Canary };
                nint emptyLen = -99;
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 1, SQL_C_WCHAR, oneByte, 1, &emptyLen));
                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "SELECT '' AS EmptyTxt"));
                Assert.Equal(SQL_SUCCESS_WITH_INFO, Api.SQLFetch(hStmt));
                Assert.Equal("01004", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal((nint)0, emptyLen);
                Assert.Equal(Canary, oneByte[0]); // Zero bytes written into 1-byte buffer!
                Assert.Equal(SQL_SUCCESS, Api.SQLCloseCursor(hStmt));

                // Finding #9: Switching SQLGetData TargetType mid-stream on same column fails cleanly with 07006.
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeStmt(hStmt, SQL_UNBIND));
                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "SELECT Txt FROM Items WHERE Code = 'a1'"));
                Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt));
                ushort* partWide = stackalloc ushort[3]; // 6 bytes -> 2 chars + NUL (partial of "alpha")
                nint remBytes = 0;
                Assert.Equal(SQL_SUCCESS_WITH_INFO, Api.SQLGetData(hStmt, 1, SQL_C_WCHAR, partWide, 6, &remBytes));
                Assert.Equal("al", new string((char*)partWide));
                byte* switchBuf = stackalloc byte[8];
                Assert.Equal(SQL_ERROR, Api.SQLGetData(hStmt, 1, SQL_C_BINARY, switchBuf, 8, &remBytes));
                Assert.Equal("07006", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(SQL_SUCCESS, Api.SQLCloseCursor(hStmt));

                // Finding #10: Failed later parameter in same set removes earlier DAE entry so SQLParamData is not prompted!
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeStmt(hStmt, SQL_RESET_PARAMS));
                nint daeFlag = SQL_DATA_AT_EXEC;
                SqlTimestampStruct badTs = new() { Year = 2024, Month = 1, Day = 1, Fraction = 1_000_000_000u }; // Finding #12.2!
                nint tsInd = sizeof(SqlTimestampStruct);
                Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 1, SQL_PARAM_INPUT, SQL_C_WCHAR, SQL_WVARCHAR, 10, 0, (void*)highBitToken, 0, &daeFlag));
                Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 2, SQL_PARAM_INPUT, SQL_C_TYPE_TIMESTAMP, SQL_TYPE_TIMESTAMP, 19, 0, &badTs, 0, &tsInd));
                Assert.Equal(SQL_ERROR, ExecDirectSql(hStmt, "SELECT ID FROM Items WHERE Code = ? AND Dt = ?"));
                Assert.Equal("22007", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(OdbcStatementState.Allocated, stmtObj.State); // Did NOT enter NeedData!

                // Finding #11: Invalid explicit ARD SQL_DESC_SCALE (-1) on SQL_C_NUMERIC returns 22003 (not clamped).
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeStmt(hStmt, SQL_UNBIND));
                SqlNumericStruct badNum = default;
                nint badNumInd = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLBindCol(hStmt, 1, SQL_C_NUMERIC, &badNum, 0, &badNumInd));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescFieldW(hArd, 1, SQL_DESC_SCALE, (void*)(nint)(-1), 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescFieldW(hArd, 1, SQL_DESC_DATA_PTR, &badNum, 0));
                Assert.Equal(SQL_SUCCESS, ExecDirectSql(hStmt, "SELECT -12.34 AS NumVal"));
                Assert.Equal(SQL_ERROR, Api.SQLFetch(hStmt));
                Assert.Equal("22003", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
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
}
