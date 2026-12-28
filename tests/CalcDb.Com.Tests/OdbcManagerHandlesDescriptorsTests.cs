using System.Runtime.InteropServices;
using CalcDb.Com.Odbc;
using CalcDb.Evidence;
using static CalcDb.Com.Odbc.OdbcAbiConstants;

namespace CalcDb.Com.Tests;

/// <summary>
/// Construction-slice tests for <c>W-L6/manager-handles-descriptors</c> (<c>qpjx</c>; II-14 §§31–35; II-16 §§23–24;
/// A-02 <c>R-ODBC-1</c>: <c>ODBC-LOAD</c>, <c>ODBC-ABI</c>, <c>ODBC-STATE</c>, <c>ODBC-DESC</c>, <c>ODBC-DIAG</c>,
/// <c>ODBC-CLIENT</c>; <c>T-PLAT-58/59</c>, <c>T-INT-02/03</c>).
/// Exercises CalcDb's x64 ODBC 3.8 driver directly through its <c>[UnmanagedCallersOnly]</c> function-table entry points
/// over frozen <c>.accdb</c>/<c>.mdb</c> fixtures without touching DAO, ADO, or OLE DB, while keeping
/// <see cref="OdbcDriverIdentity.IsObservedDriverManager"/> honestly <see langword="false"/>.
/// </summary>
public sealed unsafe class OdbcManagerHandlesDescriptorsTests
{
    // Frozen repository fixtures (probes/fixtures.json):
    private const string OleDbV2AccdbSha = "3616122cce29bd4b057713e17102cbcde53bad9f8f4f28fb479849313e87615e"; // r-oledb-odbc-v2-accdb.accdb
    private const string OleDbV2MdbSha = "7bd7ceb48b5ea4897446fa758617b0f44b31a4aa4fe744c07dcb05ddbc8a523c";   // r-oledb-odbc-v2-mdb.mdb
    private const string EncAccdbPwdSha = "a600315c68381483bc92930fd03bec53617bea16c059f904e3132f298815b610";  // r-enc-link-enc-accdb-pwd.accdb (pwd=secret1)

    private static readonly OdbcFunctionTable Api = OdbcExports.GetFunctionTable();

    private static string ExtractFixture(string dir, string fileName, string sha256)
    {
        byte[] bytes = ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(sha256);
        string path = Path.Combine(dir, fileName);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string ReadDiagSqlState(short handleType, nint handle, short recNumber = 1)
    {
        ushort* state = stackalloc ushort[6];
        ushort* msg = stackalloc ushort[256];
        int nativeError = 0;
        short msgLen = 0;
        short rc = Api.SQLGetDiagRecW(handleType, handle, recNumber, state, &nativeError, msg, 256, &msgLen);
        Assert.True(rc is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO, $"Expected diagnostic record {recNumber}, got rc={rc}.");
        return new string((char*)state, 0, 5);
    }

    private static (string SqlState, int NativeError, string Message) ReadDiagRecord(short handleType, nint handle, short recNumber = 1)
    {
        ushort* state = stackalloc ushort[6];
        ushort* msg = stackalloc ushort[512];
        int nativeError = 0;
        short msgLen = 0;
        short rc = Api.SQLGetDiagRecW(handleType, handle, recNumber, state, &nativeError, msg, 512, &msgLen);
        Assert.Equal(SQL_SUCCESS, rc);
        return (new string((char*)state, 0, 5), nativeError, new string((char*)msg, 0, msgLen));
    }

    private static short DriverConnect(nint hDbc, string connStr, out string outConnStr, ushort completion = SQL_DRIVER_NOPROMPT, short outCapacityChars = 512)
    {
        fixed (char* pIn = connStr)
        {
            ushort* pOutBuf = stackalloc ushort[Math.Max((int)outCapacityChars, 1)];
            ushort* pOut = outCapacityChars > 0 ? pOutBuf : null;
            short outLen = 0;
            short rc = Api.SQLDriverConnectW(
                hDbc,
                0,
                (ushort*)pIn,
                (short)connStr.Length,
                pOut,
                outCapacityChars,
                &outLen,
                completion);
            outConnStr = pOut is not null && outCapacityChars > 0
                ? MemoryMarshal.CreateReadOnlySpanFromNullTerminated((char*)pOut).ToString()
                : string.Empty;
            return rc;
        }
    }

    private static (nint Env, nint Dbc) AllocEnvAndDbc(uint odbcVersion = SQL_OV_ODBC3_80)
    {
        nint hEnv = 0;
        Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_ENV, SQL_NULL_HANDLE, &hEnv));
        Assert.NotEqual(SQL_NULL_HANDLE, hEnv);
        Assert.Equal(SQL_SUCCESS, Api.SQLSetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, (void*)(nuint)odbcVersion, 0));

        nint hDbc = 0;
        Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DBC, hEnv, &hDbc));
        Assert.NotEqual(SQL_NULL_HANDLE, hDbc);
        return (hEnv, hDbc);
    }

    private static string GetInfoString(nint hDbc, ushort infoType)
    {
        ushort* buf = stackalloc ushort[512];
        short bytesLen = 0;
        Assert.Equal(SQL_SUCCESS, Api.SQLGetInfoW(hDbc, infoType, buf, (short)(512 * sizeof(ushort)), &bytesLen));
        return new string((char*)buf, 0, bytesLen / sizeof(ushort));
    }

    private static ushort GetInfoUShort(nint hDbc, ushort infoType)
    {
        ushort value = 0xFFFF;
        short len = 0;
        Assert.Equal(SQL_SUCCESS, Api.SQLGetInfoW(hDbc, infoType, &value, sizeof(ushort), &len));
        Assert.Equal(sizeof(ushort), len);
        return value;
    }

    private static uint GetInfoUInt(nint hDbc, ushort infoType)
    {
        uint value = 0xFFFF_FFFF;
        short len = 0;
        Assert.Equal(SQL_SUCCESS, Api.SQLGetInfoW(hDbc, infoType, &value, sizeof(uint), &len));
        Assert.Equal(sizeof(uint), len);
        return value;
    }

    // -------------------------------------------------------------------------
    // 1. ODBC-ABI & ODBC-LOAD (T-PLAT-58, T-PLAT-59, T-INT-02/03)
    // -------------------------------------------------------------------------

    [Fact]
    public void OdbcAbi_WindowsX64_widths_numeric_witness_and_guarded_stride32_addressing()
    {
        // II-14 §32 Figure F-178; Windows SDK 10.0.26100.0 sqltypes.h; T-PLAT-58, T-INT-02/03.
        OdbcAbiManifest abi = OdbcAbiManifest.WindowsX64;
        Assert.Equal("win-x64", abi.TargetPlatform);
        Assert.Equal(8, abi.SqlHandleSize);
        Assert.Equal(8, abi.SqlLenSize);
        Assert.Equal(8, abi.SqlULenSize);
        Assert.Equal(8, abi.SqlSetPosIRowSize);
        Assert.Equal(2, abi.SqlWCharSize);
        Assert.Equal(2, abi.SqlReturnSize);
        Assert.Equal(2, abi.SqlSmallIntSize);
        Assert.Equal(2, abi.SqlUSmallIntSize);
        Assert.Equal(4, abi.SqlIntegerSize);
        Assert.Equal(4, abi.SqlUIntegerSize);
        Assert.Equal(8, abi.SqlPointerSize);
        Assert.Equal(6, abi.SqlDateStructSize);
        Assert.Equal(6, abi.SqlTimeStructSize);
        Assert.Equal(16, abi.SqlTimestampStructSize);
        Assert.Equal(19, abi.SqlNumericStructSize);

        // II-14 §32 constructed SQL_NUMERIC_STRUCT witness for -12.34:
        // precision 4, scale 2, sign 0 (negative), little-endian magnitude 1234 = D2 04.
        SqlNumericStruct num = SqlNumericStruct.FromDecimal(-12.34m);
        Assert.Equal((byte)4, num.Precision);
        Assert.Equal((sbyte)2, num.Scale);
        Assert.Equal((byte)0, num.Sign);
        Assert.Equal((byte)0xD2, num.Val[0]);
        Assert.Equal((byte)0x04, num.Val[1]);
        for (int i = 2; i < 16; i++)
        {
            Assert.Equal((byte)0, num.Val[i]);
        }

        // II-14 §32 Figure F-179 / T-PLAT-59: 2-row x64 row-wise stride-32 layout with guard canaries.
        // Row 0: id@0 (4), id_ind@8 (8), text[4]@16 (8), text_ind@24 (8).
        // Row 1: text_ind at absolute offset 56, writing 8-byte SQL_NULL_DATA (-1 = FF FF FF FF FF FF FF FF).
        const int canaryBytes = 16;
        const int rowStride = 32;
        const int rowCount = 2;
        byte* raw = (byte*)NativeMemory.Alloc(canaryBytes + (rowStride * rowCount) + canaryBytes);
        try
        {
            new Span<byte>(raw, canaryBytes + (rowStride * rowCount) + canaryBytes).Fill(0xCC);
            nint rowBase = (nint)(raw + canaryBytes);

            Assert.True(OdbcBufferAddressing.TryComputeCellAddress(rowBase + 0, bindOffset: 0, rowIndex: 0, elementStride: rowStride, out nint r0Id));
            Assert.True(OdbcBufferAddressing.TryComputeCellAddress(rowBase + 8, bindOffset: 0, rowIndex: 0, elementStride: rowStride, out nint r0IdInd));
            Assert.True(OdbcBufferAddressing.TryComputeCellAddress(rowBase + 16, bindOffset: 0, rowIndex: 0, elementStride: rowStride, out nint r0Text));
            Assert.True(OdbcBufferAddressing.TryComputeCellAddress(rowBase + 24, bindOffset: 0, rowIndex: 0, elementStride: rowStride, out nint r0TextInd));
            Assert.True(OdbcBufferAddressing.TryComputeCellAddress(rowBase + 24, bindOffset: 0, rowIndex: 1, elementStride: rowStride, out nint r1TextInd));

            Assert.Equal(56, r1TextInd - rowBase);
            *(int*)r0Id = 42;
            *(nint*)r0IdInd = 4;
            ((ushort*)r0Text)[0] = 'A';
            ((ushort*)r0Text)[1] = '\u03A9';
            ((ushort*)r0Text)[2] = 0;
            *(nint*)r0TextInd = 4;
            *(nint*)r1TextInd = SQL_NULL_DATA;

            // Verify all 8 bytes of row 1's SQL_NULL_DATA indicator are 0xFF (never 4-byte legacy truncation).
            ReadOnlySpan<byte> r1IndBytes = new((byte*)r1TextInd, 8);
            foreach (byte b in r1IndBytes)
            {
                Assert.Equal((byte)0xFF, b);
            }

            // Verify leading and trailing canaries remain completely untouched.
            for (int i = 0; i < canaryBytes; i++)
            {
                Assert.Equal((byte)0xCC, raw[i]);
                Assert.Equal((byte)0xCC, raw[canaryBytes + (rowStride * rowCount) + i]);
            }

            // Positive bindOffset shifts cleanly without accumulating; null unbound pointer stays unbound (0).
            Assert.True(OdbcBufferAddressing.TryComputeCellAddress(rowBase + 0, bindOffset: 16, rowIndex: 1, elementStride: rowStride, out nint shifted));
            Assert.Equal(rowBase + 48, shifted);
            Assert.True(OdbcBufferAddressing.TryComputeCellAddress(basePtr: 0, bindOffset: 16, rowIndex: 1, elementStride: rowStride, out nint unbound));
            Assert.Equal(0, unbound);

            // Overflow is rejected cleanly before any pointer dereference.
            Assert.False(OdbcBufferAddressing.TryComputeCellAddress(basePtr: nint.MaxValue - 4, bindOffset: 16, rowIndex: 0, elementStride: rowStride, out _));
            Assert.False(OdbcBufferAddressing.TryComputeCellAddress(basePtr: rowBase, bindOffset: 0, rowIndex: nuint.MaxValue, elementStride: rowStride, out _));
        }
        finally
        {
            NativeMemory.Free(raw);
        }
    }

    [Fact]
    public void OdbcLoad_DirectDriverLane_provenance_function_table_and_honest_SQLGetFunctions()
    {
        // ODBC-LOAD, ODBC-CLIENT, II-14 §31: direct-driver constructed lane must honestly report IsObservedDriverManager == false.
        OdbcDriverIdentity id = OdbcDriverIdentity.DefaultDirectModel;
        Assert.False(id.IsObservedDriverManager);
        Assert.Equal(OdbcVerificationLane.DirectDriverConstructedModel, id.VerificationLane);
        Assert.Equal("03.80", id.DriverOdbcVersion);
        Assert.True(id.UsesUnicodeEntryPoints);

        // All 22 unmanaged export function pointers must be populated.
        Assert.True(Api.SQLAllocHandle != null);
        Assert.True(Api.SQLFreeHandle != null);
        Assert.True(Api.SQLDriverConnectW != null);
        Assert.True(Api.SQLConnectW != null);
        Assert.True(Api.SQLDisconnect != null);
        Assert.True(Api.SQLFreeStmt != null);
        Assert.True(Api.SQLCloseCursor != null);
        Assert.True(Api.SQLGetDiagRecW != null);
        Assert.True(Api.SQLGetDiagFieldW != null);
        Assert.True(Api.SQLGetInfoW != null);
        Assert.True(Api.SQLGetFunctions != null);
        Assert.True(Api.SQLGetEnvAttr != null);
        Assert.True(Api.SQLSetEnvAttr != null);
        Assert.True(Api.SQLGetConnectAttrW != null);
        Assert.True(Api.SQLSetConnectAttrW != null);
        Assert.True(Api.SQLGetStmtAttrW != null);
        Assert.True(Api.SQLSetStmtAttrW != null);
        Assert.True(Api.SQLGetDescFieldW != null);
        Assert.True(Api.SQLSetDescFieldW != null);
        Assert.True(Api.SQLGetDescRecW != null);
        Assert.True(Api.SQLSetDescRec != null);
        Assert.True(Api.SQLCopyDesc != null);

        (nint hEnv, nint hDbc) = AllocEnvAndDbc();
        try
        {
            // Verify handles use full 64-bit values (> uint.MaxValue) so 32-bit truncation would fail immediately.
            Assert.True((ulong)hEnv > uint.MaxValue);
            Assert.True((ulong)hDbc > uint.MaxValue);

            ushort supported = 0;
            Assert.Equal(SQL_SUCCESS, Api.SQLGetFunctions(hDbc, SQL_API_SQLALLOCHANDLE, &supported));
            Assert.Equal((ushort)SQL_TRUE, supported);
            Assert.Equal(SQL_SUCCESS, Api.SQLGetFunctions(hDbc, SQL_API_SQLCOPYDESC, &supported));
            Assert.Equal((ushort)SQL_TRUE, supported);

            // Honest capability advertisement (II-14 §31, r-odbc-1-dm/odbc-catalog-functions-accdb-mdb):
            // implemented functions (including SQLSetPos and the 7 ACE catalog functions) return SQL_TRUE;
            // ACE-unsupported catalog functions (SQLPrimaryKeys, SQLForeignKeys) and SQLBulkOperations remain SQL_FALSE.
            Assert.Equal(SQL_SUCCESS, Api.SQLGetFunctions(hDbc, SQL_API_SQLFETCH, &supported));
            Assert.Equal((ushort)SQL_TRUE, supported);
            Assert.Equal(SQL_SUCCESS, Api.SQLGetFunctions(hDbc, SQL_API_SQLGETDATA, &supported));
            Assert.Equal((ushort)SQL_TRUE, supported);
            Assert.Equal(SQL_SUCCESS, Api.SQLGetFunctions(hDbc, SQL_API_SQLENDTRAN, &supported));
            Assert.Equal((ushort)SQL_TRUE, supported);
            Assert.Equal(SQL_SUCCESS, Api.SQLGetFunctions(hDbc, SQL_API_SQLCANCEL, &supported));
            Assert.Equal((ushort)SQL_TRUE, supported);
            Assert.Equal(SQL_SUCCESS, Api.SQLGetFunctions(hDbc, SQL_API_SQLCANCELHANDLE, &supported));
            Assert.Equal((ushort)SQL_TRUE, supported);
            Assert.Equal(SQL_SUCCESS, Api.SQLGetFunctions(hDbc, SQL_API_SQLSETPOS, &supported));
            Assert.Equal((ushort)SQL_TRUE, supported);
            Assert.Equal(SQL_SUCCESS, Api.SQLGetFunctions(hDbc, SQL_API_SQLTABLES, &supported));
            Assert.Equal((ushort)SQL_TRUE, supported);
            Assert.Equal(SQL_SUCCESS, Api.SQLGetFunctions(hDbc, SQL_API_SQLPRIMARYKEYS, &supported));
            Assert.Equal((ushort)SQL_FALSE, supported);
            Assert.Equal(SQL_SUCCESS, Api.SQLGetFunctions(hDbc, SQL_API_SQLFOREIGNKEYS, &supported));
            Assert.Equal((ushort)SQL_FALSE, supported);

            // SQL_API_ODBC3_ALL_FUNCTIONS 250-word bitmask matches individual queries.
            ushort* bitmap = stackalloc ushort[SQL_API_ODBC3_ALL_FUNCTIONS_SIZE];
            Assert.Equal(SQL_SUCCESS, Api.SQLGetFunctions(hDbc, SQL_API_ODBC3_ALL_FUNCTIONS, bitmap));
            static bool HasBit(ushort* map, ushort fnId) => (map[fnId >> 4] & (1 << (fnId & 0xF))) != 0;
            Assert.True(HasBit(bitmap, SQL_API_SQLDRIVERCONNECT));
            Assert.True(HasBit(bitmap, SQL_API_SQLGETDIAGREC));
            Assert.True(HasBit(bitmap, SQL_API_SQLSETDESCFIELD));
            Assert.True(HasBit(bitmap, SQL_API_SQLFETCH));
            Assert.True(HasBit(bitmap, SQL_API_SQLENDTRAN));
            Assert.True(HasBit(bitmap, SQL_API_SQLCANCEL));
            Assert.True(HasBit(bitmap, SQL_API_SQLCANCELHANDLE));
            Assert.True(HasBit(bitmap, SQL_API_SQLSETPOS));
            Assert.True(HasBit(bitmap, SQL_API_SQLTABLES));
            Assert.True(HasBit(bitmap, SQL_API_SQLCOLUMNS));
            Assert.True(HasBit(bitmap, SQL_API_SQLSTATISTICS));
            Assert.True(HasBit(bitmap, SQL_API_SQLGETTYPEINFO));
            Assert.True(HasBit(bitmap, SQL_API_SQLSPECIALCOLUMNS));
            Assert.True(HasBit(bitmap, SQL_API_SQLPROCEDURES));
            Assert.True(HasBit(bitmap, SQL_API_SQLPROCEDURECOLUMNS));
            Assert.False(HasBit(bitmap, SQL_API_SQLPRIMARYKEYS));
            Assert.False(HasBit(bitmap, SQL_API_SQLFOREIGNKEYS));
            Assert.False(HasBit(bitmap, SQL_API_SQLBULKOPERATIONS));
        }
        finally
        {
            Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc));
            Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_ENV, hEnv));
        }
    }

    // -------------------------------------------------------------------------
    // 2. ODBC-STATE: ENV -> DBC -> STMT/DESC hierarchy, real files, state errors
    // -------------------------------------------------------------------------

    [Fact]
    public void OdbcState_Env_requires_OdbcVersion_and_blocks_free_with_live_connections()
    {
        // Reject non-null parent when allocating ENV.
        nint badEnv = 0;
        Assert.Equal(SQL_INVALID_HANDLE, Api.SQLAllocHandle(SQL_HANDLE_ENV, 1234, &badEnv));
        Assert.Equal(SQL_NULL_HANDLE, badEnv);

        nint hEnv = 0;
        Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_ENV, SQL_NULL_HANDLE, &hEnv));
        try
        {
            // Allocating DBC before SQL_ATTR_ODBC_VERSION fails with HY010.
            nint hDbc = 0;
            Assert.Equal(SQL_ERROR, Api.SQLAllocHandle(SQL_HANDLE_DBC, hEnv, &hDbc));
            Assert.Equal(SQL_NULL_HANDLE, hDbc);
            Assert.Equal("HY010", ReadDiagSqlState(SQL_HANDLE_ENV, hEnv));

            // Reading SQL_ATTR_ODBC_VERSION before setting fails with HY010.
            uint ver = 0;
            Assert.Equal(SQL_ERROR, Api.SQLGetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, &ver, 0, null));
            Assert.Equal("HY010", ReadDiagSqlState(SQL_HANDLE_ENV, hEnv));

            // ODBC 2.x, 3.0 & 3.80 accepted (sealed r-odbc-1-dm/odbc-load-info-state-accdb-mdb); invalid value rejected (HY024).
            Assert.Equal(SQL_SUCCESS, Api.SQLSetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, (void*)SQL_OV_ODBC2, 0));
            Assert.Equal(SQL_SUCCESS, Api.SQLGetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, &ver, 0, null));
            Assert.Equal(SQL_OV_ODBC2, ver);
            Assert.Equal(SQL_ERROR, Api.SQLSetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, (void*)999, 0));
            Assert.Equal("HY024", ReadDiagSqlState(SQL_HANDLE_ENV, hEnv));
            Assert.Equal(SQL_SUCCESS, Api.SQLSetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, (void*)SQL_OV_ODBC3, 0));
            Assert.Equal(SQL_SUCCESS, Api.SQLGetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, &ver, 0, null));
            Assert.Equal(SQL_OV_ODBC3, ver);
            Assert.Equal(SQL_SUCCESS, Api.SQLSetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, (void*)SQL_OV_ODBC3_80, 0));
            Assert.Equal(SQL_SUCCESS, Api.SQLGetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, &ver, 0, null));
            Assert.Equal(SQL_OV_ODBC3_80, ver);

            // SQL_ATTR_OUTPUT_NTS = SQL_FALSE refused with HYC00.
            Assert.Equal(SQL_ERROR, Api.SQLSetEnvAttr(hEnv, SQL_ATTR_OUTPUT_NTS, (void*)SQL_FALSE, 0));
            Assert.Equal("HYC00", ReadDiagSqlState(SQL_HANDLE_ENV, hEnv));

            // Now DBC allocation succeeds; changing version or freeing ENV while DBC lives fails HY010.
            Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DBC, hEnv, &hDbc));
            try
            {
                Assert.Equal(SQL_ERROR, Api.SQLSetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, (void*)SQL_OV_ODBC3, 0));
                Assert.Equal("HY010", ReadDiagSqlState(SQL_HANDLE_ENV, hEnv));

                Assert.Equal(SQL_ERROR, Api.SQLFreeHandle(SQL_HANDLE_ENV, hEnv));
                Assert.Equal("HY010", ReadDiagSqlState(SQL_HANDLE_ENV, hEnv));
            }
            finally
            {
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc));
            }

            // Freed DBC never aliases and returns SQL_INVALID_HANDLE.
            Assert.Equal(SQL_INVALID_HANDLE, Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc));
            nint hDbc2 = 0;
            Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DBC, hEnv, &hDbc2));
            Assert.NotEqual(hDbc, hDbc2);
            Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc2));
        }
        finally
        {
            Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_ENV, hEnv));
        }

        Assert.Equal(SQL_INVALID_HANDLE, Api.SQLFreeHandle(SQL_HANDLE_ENV, hEnv));
    }

    [Fact]
    public void OdbcState_Dbc_connects_real_Accdb_Mdb_and_encrypted_Accdb_with_GetInfo_and_disconnect_cleanup()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "v2.accdb", OleDbV2AccdbSha);
            string mdbPath = ExtractFixture(tempDir, "v2.mdb", OleDbV2MdbSha);
            string encPath = ExtractFixture(tempDir, "enc.accdb", EncAccdbPwdSha);

            (nint hEnv, nint hDbc) = AllocEnvAndDbc();
            try
            {
                // Disconnected state checks (08003).
                nint hStmt = 0;
                nint hDesc = 0;
                Assert.Equal(SQL_ERROR, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc, &hStmt));
                Assert.Equal("08003", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));
                Assert.Equal(SQL_ERROR, Api.SQLAllocHandle(SQL_HANDLE_DESC, hDbc, &hDesc));
                Assert.Equal("08003", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));
                Assert.Equal(SQL_ERROR, Api.SQLDisconnect(hDbc));
                Assert.Equal("08003", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));
                Assert.Equal(SQL_ERROR, Api.SQLGetInfoW(hDbc, SQL_DRIVER_NAME, null, 0, null));
                Assert.Equal("08003", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));

                int dead = -1;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetConnectAttrW(hDbc, SQL_ATTR_CONNECTION_DEAD, &dead, 0, null));
                Assert.Equal(SQL_CD_TRUE, dead);

                // Connect to real ACCDB with ReadOnly=1 via SQLDriverConnectW.
                string connStr = $"Driver={{Microsoft Access Driver (*.mdb, *.accdb)}};DBQ={{{accdbPath}}};ReadOnly=1;Uid=Admin;";
                Assert.Equal(SQL_SUCCESS, DriverConnect(hDbc, connStr, out string outStr));
                Assert.Contains("DBQ=", outStr, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("ReadOnly=1", outStr, StringComparison.OrdinalIgnoreCase);

                // Connection is live and directly backed by CalcDb.Catalog/Storage (never DAO/ADO/OLE DB).
                Assert.Equal(SQL_SUCCESS, Api.SQLGetConnectAttrW(hDbc, SQL_ATTR_CONNECTION_DEAD, &dead, 0, null));
                Assert.Equal(SQL_CD_FALSE, dead);
                Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_DBC, hDbc, out OdbcConnectionHandle? dbcObj) && dbcObj is not null);
                Assert.NotNull(dbcObj.Database);
                Assert.True(dbcObj.Database!.TryResolveTable("Items", out _, out var itemsDef, out _));
                Assert.NotNull(itemsDef);
                Assert.True(itemsDef!.Columns.Count > 0);

                // Double connect fails 08002; freeing connected DBC fails HY010.
                Assert.Equal(SQL_ERROR, DriverConnect(hDbc, connStr, out _));
                Assert.Equal("08002", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));
                Assert.Equal(SQL_ERROR, Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc));
                Assert.Equal("HY010", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));

                // Core SQLGetInfoW metadata verification.
                Assert.Equal("CalcDb.dll", GetInfoString(hDbc, SQL_DRIVER_NAME));
                Assert.Equal("03.80", GetInfoString(hDbc, SQL_DRIVER_ODBC_VER));
                Assert.Equal("CalcDb Jet/ACE", GetInfoString(hDbc, SQL_DBMS_NAME));
                Assert.Equal("`", GetInfoString(hDbc, SQL_IDENTIFIER_QUOTE_CHAR));
                Assert.Equal("Y", GetInfoString(hDbc, SQL_DATA_SOURCE_READ_ONLY));
                Assert.Equal("Admin", GetInfoString(hDbc, SQL_USER_NAME));
                Assert.Equal((ushort)64, GetInfoUShort(hDbc, SQL_MAX_COLUMN_NAME_LEN));
                Assert.Equal((ushort)64, GetInfoUShort(hDbc, SQL_MAX_TABLE_NAME_LEN));
                Assert.Equal((ushort)64, GetInfoUShort(hDbc, SQL_MAX_IDENTIFIER_LEN));
                Assert.Equal((ushort)SQL_TC_DML, GetInfoUShort(hDbc, SQL_TXN_CAPABLE));
                Assert.Equal((ushort)SQL_CB_CLOSE, GetInfoUShort(hDbc, SQL_CURSOR_ROLLBACK_BEHAVIOR));
                Assert.Equal(SQL_TXN_READ_COMMITTED, GetInfoUInt(hDbc, SQL_DEFAULT_TXN_ISOLATION));
                Assert.Equal(SQL_TXN_READ_COMMITTED, GetInfoUInt(hDbc, SQL_TXN_ISOLATION_OPTION));
                Assert.Equal(SQL_GD_ANY_COLUMN | SQL_GD_ANY_ORDER | SQL_GD_BLOCK | SQL_GD_BOUND, GetInfoUInt(hDbc, SQL_GETDATA_EXTENSIONS));
                Assert.Equal(SQL_AM_NONE, GetInfoUInt(hDbc, SQL_ASYNC_MODE));

                // SQLGetInfoW byte-unit truncation posts 01004 and reports exact full byte length.
                ushort* smallBuf = stackalloc ushort[4]; // 8 bytes -> fits 3 chars + NUL
                short fullBytes = 0;
                Assert.Equal(SQL_SUCCESS_WITH_INFO, Api.SQLGetInfoW(hDbc, SQL_DRIVER_NAME, smallBuf, 8, &fullBytes));
                Assert.Equal((short)("CalcDb.dll".Length * sizeof(ushort)), fullBytes);
                Assert.Equal("Cal", new string((char*)smallBuf));
                Assert.Equal("01004", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));

                // Unsupported InfoType refuses honestly with HY096 + NotModelled.OdbcInfoType.
                Assert.Equal(SQL_ERROR, Api.SQLGetInfoW(hDbc, 60000, null, 0, null));
                Assert.Equal("HY096", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));
                Assert.Equal("NotModelled.OdbcInfoType(60000)", dbcObj.LastRefusalReason);

                // Allocate child STMT and explicit DESC, then verify SQLDisconnect closes & frees all children.
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc, &hStmt));
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DESC, hDbc, &hDesc));
                nint hArd = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt, SQL_ATTR_APP_ROW_DESC, &hArd, sizeof(nint), null));

                Assert.Equal(SQL_SUCCESS, Api.SQLDisconnect(hDbc));
                Assert.Equal(SQL_INVALID_HANDLE, Api.SQLFreeHandle(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(SQL_INVALID_HANDLE, Api.SQLFreeHandle(SQL_HANDLE_DESC, hDesc));
                Assert.Equal(SQL_INVALID_HANDLE, Api.SQLFreeHandle(SQL_HANDLE_DESC, hArd));

                // Reconnect same DBC to Jet 4 .mdb via SQLConnectW directly.
                fixed (char* pMdb = mdbPath)
                fixed (char* pUid = "Admin")
                {
                    Assert.Equal(SQL_SUCCESS, Api.SQLConnectW(hDbc, (ushort*)pMdb, SQL_NTS, (ushort*)pUid, SQL_NTS, null, 0));
                }
                Assert.Equal(Path.GetFullPath(mdbPath), GetInfoString(hDbc, SQL_DATABASE_NAME));
                Assert.Equal(SQL_SUCCESS, Api.SQLDisconnect(hDbc));

                // Encrypted ACCDB: wrong password -> 28000; right password (secret1) -> SQL_SUCCESS + OutConnectionString truncation check.
                Assert.Equal(SQL_ERROR, DriverConnect(hDbc, $"DBQ={{{encPath}}};Pwd=wrongpw;", out _));
                Assert.Equal("28000", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));

                Assert.Equal(SQL_SUCCESS_WITH_INFO, DriverConnect(hDbc, $"DBQ={{{encPath}}};Pwd=secret1;", out string truncOut, outCapacityChars: 12));
                Assert.Equal(11, truncOut.Length);
                Assert.Equal("01004", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));
                Assert.Equal(SQL_SUCCESS, Api.SQLDisconnect(hDbc));
            }
            finally
            {
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc));
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_ENV, hEnv));
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void OdbcState_Dbc_negative_connection_controls_match_honest_refusals()
    {
        // Covers r-oledb-odbc/odbc-path-free-connections failure classes + README security/dialog boundaries.
        (nint hEnv, nint hDbc) = AllocEnvAndDbc();
        try
        {
            Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_DBC, hDbc, out OdbcConnectionHandle? dbcObj) && dbcObj is not null);

            // Missing DBQ under SQL_DRIVER_NOPROMPT -> 08001.
            Assert.Equal(SQL_ERROR, DriverConnect(hDbc, "Driver={Microsoft Access Driver (*.mdb, *.accdb)};", out _));
            Assert.Equal("08001", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));

            // Interactive prompt refused honestly -> HY000 + NotModelled.OdbcInteractivePrompt.
            Assert.Equal(SQL_ERROR, DriverConnect(hDbc, "Driver={CalcDb ODBC Driver};", out _, completion: SQL_DRIVER_PROMPT));
            Assert.Equal("HY000", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));
            Assert.Equal("NotModelled.OdbcInteractivePrompt", dbcObj.LastRefusalReason);

            // Unknown external driver -> IM002 + NotModelled.OdbcExternalDriver.
            Assert.Equal(SQL_ERROR, DriverConnect(hDbc, "Driver={Nonexistent Driver};DBQ=C:\\missing.accdb;", out _));
            Assert.Equal("IM002", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));
            Assert.StartsWith("NotModelled.OdbcExternalDriver", dbcObj.LastRefusalReason, StringComparison.Ordinal);

            // Named DSN lookup -> IM002 + NotModelled.OdbcDsnLookup.
            Assert.Equal(SQL_ERROR, DriverConnect(hDbc, "DSN=DoesNotExist;", out _));
            Assert.Equal("IM002", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));
            Assert.Equal("NotModelled.OdbcDsnLookup", dbcObj.LastRefusalReason);

            fixed (char* pDsn = "DoesNotExist")
            {
                Assert.Equal(SQL_ERROR, Api.SQLConnectW(hDbc, (ushort*)pDsn, SQL_NTS, null, 0, null, 0));
                Assert.Equal("IM002", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));
                Assert.Equal("NotModelled.OdbcDsnLookup", dbcObj.LastRefusalReason);
            }

            // Missing DBQ file -> HY000 with native error -1811.
            string absent = Path.Combine(Path.GetTempPath(), $"no-such-file-{Guid.NewGuid():N}.accdb");
            Assert.Equal(SQL_ERROR, DriverConnect(hDbc, $"DBQ={{{absent}}};", out _));
            var (state, nativeErr, _) = ReadDiagRecord(SQL_HANDLE_DBC, hDbc);
            Assert.Equal("HY000", state);
            Assert.Equal(-1811, nativeErr);

            // Non-Admin Uid (MDB workgroup security) -> 28000 + NotModelled.OdbcWorkgroupSecurity.
            Assert.Equal(SQL_ERROR, DriverConnect(hDbc, $"DBQ={{{absent}}};Uid=Alice;", out _));
            Assert.Equal("28000", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));
            Assert.Equal("NotModelled.OdbcWorkgroupSecurity", dbcObj.LastRefusalReason);

            // Enabling async connection operations -> HYC00 + NotModelled.OdbcAsyncConnection.
            Assert.Equal(SQL_ERROR, Api.SQLSetConnectAttrW(hDbc, SQL_ATTR_ASYNC_DBC_FUNCTIONS_ENABLE, (void*)SQL_ASYNC_DBC_ENABLE_ON, 0));
            Assert.Equal("HYC00", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));
            Assert.Equal("NotModelled.OdbcAsyncConnection", dbcObj.LastRefusalReason);
        }
        finally
        {
            Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc));
            Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_ENV, hEnv));
        }
    }

    [Fact]
    public void OdbcState_Stmt_state_machine_enforces_24000_and_HY010_transitions()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-stmt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "v2.accdb", OleDbV2AccdbSha);
            (nint hEnv, nint hDbc) = AllocEnvAndDbc();
            try
            {
                Assert.Equal(SQL_SUCCESS, DriverConnect(hDbc, $"DBQ={{{accdbPath}}};", out _));
                nint hStmt = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc, &hStmt));
                Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmtObj) && stmtObj is not null);
                Assert.Equal(OdbcStatementState.Allocated, stmtObj.State);

                // SQLCloseCursor requires an open cursor (24000); SQLFreeStmt(SQL_CLOSE) succeeds when no cursor is open.
                Assert.Equal(SQL_ERROR, Api.SQLCloseCursor(hStmt));
                Assert.Equal("24000", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeStmt(hStmt, SQL_CLOSE));

                // SQL_ATTR_ROW_NUMBER fails 24000 when no cursor is open.
                nuint rowNum = 0;
                Assert.Equal(SQL_ERROR, Api.SQLGetStmtAttrW(hStmt, SQL_ATTR_ROW_NUMBER, &rowNum, 0, null));
                Assert.Equal("24000", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));

                // Transition Allocated -> Prepared -> CursorOpen.
                Assert.True(stmtObj.TryTransitionTo(OdbcStatementState.Prepared, out _, out _, "SELECT * FROM Items"));
                Assert.True(stmtObj.TryTransitionTo(OdbcStatementState.CursorOpen, out _, out _));
                stmtObj.CurrentRowNumber = 1;

                // While CursorOpen: re-preparing/executing fails 24000; mutating cursor type fails 24000; ROW_NUMBER succeeds.
                Assert.False(stmtObj.TryTransitionTo(OdbcStatementState.Prepared, out string s1, out _));
                Assert.Equal("24000", s1);
                Assert.False(stmtObj.TryTransitionTo(OdbcStatementState.Executed, out string s2, out _));
                Assert.Equal("24000", s2);

                Assert.Equal(SQL_ERROR, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_CURSOR_TYPE, (void*)SQL_CURSOR_STATIC, 0));
                Assert.Equal("24000", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));

                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt, SQL_ATTR_ROW_NUMBER, &rowNum, 0, null));
                Assert.Equal((nuint)1, rowNum);

                // SQLCloseCursor returns CursorOpen -> Prepared (keeping prepared plan).
                Assert.Equal(SQL_SUCCESS, Api.SQLCloseCursor(hStmt));
                Assert.Equal(OdbcStatementState.Prepared, stmtObj.State);
                Assert.True(stmtObj.HasPreparedPlan);

                // Enter NeedData: SQLCloseCursor, SQLFreeStmt(SQL_UNBIND/RESET_PARAMS), and SQLSetStmtAttrW refuse HY010.
                Assert.True(stmtObj.TryTransitionTo(OdbcStatementState.NeedData, out _, out _));
                Assert.Equal(SQL_ERROR, Api.SQLCloseCursor(hStmt));
                Assert.Equal("HY010", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(SQL_ERROR, Api.SQLFreeStmt(hStmt, SQL_UNBIND));
                Assert.Equal("HY010", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(SQL_ERROR, Api.SQLFreeStmt(hStmt, SQL_RESET_PARAMS));
                Assert.Equal("HY010", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(SQL_ERROR, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_MAX_ROWS, (void*)10, 0));
                Assert.Equal("HY010", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));

                // Enter SuspendedUnresolved: SQLFreeHandle refuses HY010 until retired to Allocated.
                Assert.True(stmtObj.TryTransitionTo(OdbcStatementState.SuspendedUnresolved, out _, out _));
                Assert.Equal(SQL_ERROR, Api.SQLFreeHandle(SQL_HANDLE_STMT, hStmt));
                Assert.Equal("HY010", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.False(stmtObj.TryTransitionTo(OdbcStatementState.Prepared, out string s3, out _));
                Assert.Equal("HY010", s3);

                // Retire unresolved operation -> Allocated, then verify SQLFreeStmt(SQL_UNBIND/RESET_PARAMS/DROP).
                Assert.True(stmtObj.TryTransitionTo(OdbcStatementState.Allocated, out _, out _));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescFieldW(stmtObj.ActiveArd.HandleValue, 0, SQL_DESC_COUNT, (void*)2, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeStmt(hStmt, SQL_UNBIND));
                Assert.Equal((short)0, stmtObj.ActiveArd.Count);

                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescFieldW(stmtObj.ActiveApd.HandleValue, 0, SQL_DESC_COUNT, (void*)3, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeStmt(hStmt, SQL_RESET_PARAMS));
                Assert.Equal((short)0, stmtObj.ActiveApd.Count);

                // Invalid SQLFreeStmt option -> HY092; SQL_DROP frees statement and implicit descriptors.
                Assert.Equal(SQL_ERROR, Api.SQLFreeStmt(hStmt, 99));
                Assert.Equal("HY092", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                nint implicitArd = stmtObj.ImplicitArd.HandleValue;
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeStmt(hStmt, SQL_DROP));
                Assert.Equal(SQL_INVALID_HANDLE, Api.SQLFreeHandle(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(SQL_INVALID_HANDLE, Api.SQLFreeHandle(SQL_HANDLE_DESC, implicitArd));

                Assert.Equal(SQL_SUCCESS, Api.SQLDisconnect(hDbc));
            }
            finally
            {
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc));
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_ENV, hEnv));
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 3. ODBC-DESC: 4 automatic descriptors, explicit sharing, HY016, HY017, SQLCopyDesc
    // -------------------------------------------------------------------------

    [Fact]
    public void OdbcDesc_four_automatic_descriptors_HY016_HY017_shared_explicit_revert_and_CopyDesc()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-desc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "v2.accdb", OleDbV2AccdbSha);
            (nint hEnv, nint hDbc1) = AllocEnvAndDbc();
            nint hDbc2 = 0;
            Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DBC, hEnv, &hDbc2));
            try
            {
                Assert.Equal(SQL_SUCCESS, DriverConnect(hDbc1, $"DBQ={{{accdbPath}}};", out _));
                Assert.Equal(SQL_SUCCESS, DriverConnect(hDbc2, $"DBQ={{{accdbPath}}};", out _));

                nint hStmt1 = 0;
                nint hStmt2 = 0;
                nint hStmtOtherConn = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc1, &hStmt1));
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc1, &hStmt2));
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc2, &hStmtOtherConn));

                // Fetch all 4 automatic descriptors for stmt1.
                nint ard1 = 0, apd1 = 0, ird1 = 0, ipd1 = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt1, SQL_ATTR_APP_ROW_DESC, &ard1, sizeof(nint), null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt1, SQL_ATTR_APP_PARAM_DESC, &apd1, sizeof(nint), null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt1, SQL_ATTR_IMP_ROW_DESC, &ird1, sizeof(nint), null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt1, SQL_ATTR_IMP_PARAM_DESC, &ipd1, sizeof(nint), null));

                Assert.Equal(4, new HashSet<nint> { ard1, apd1, ird1, ipd1 }.Count);

                // Every automatic descriptor reports SQL_DESC_ALLOC_AUTO and refuses SQLFreeHandle with HY017.
                foreach (nint autoDesc in new[] { ard1, apd1, ird1, ipd1 })
                {
                    short allocType = 0;
                    Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(autoDesc, 0, SQL_DESC_ALLOC_TYPE, &allocType, 0, null));
                    Assert.Equal(SQL_DESC_ALLOC_AUTO, allocType);

                    Assert.Equal(SQL_ERROR, Api.SQLFreeHandle(SQL_HANDLE_DESC, autoDesc));
                    Assert.Equal("HY017", ReadDiagSqlState(SQL_HANDLE_DESC, autoDesc));
                }

                // Replacing IRD/IPD via SQLSetStmtAttrW refuses with HY017.
                Assert.Equal(SQL_ERROR, Api.SQLSetStmtAttrW(hStmt1, SQL_ATTR_IMP_ROW_DESC, (void*)SQL_NULL_HANDLE, 0));
                Assert.Equal("HY017", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt1));
                Assert.Equal(SQL_ERROR, Api.SQLSetStmtAttrW(hStmt1, SQL_ATTR_IMP_PARAM_DESC, (void*)SQL_NULL_HANDLE, 0));
                Assert.Equal("HY017", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt1));

                // Modifying IRD fields or calling SQLSetDescRec / SQLCopyDesc into IRD refuses with HY016.
                Assert.Equal(SQL_ERROR, Api.SQLSetDescFieldW(ird1, 0, SQL_DESC_COUNT, (void*)1, 0));
                Assert.Equal("HY016", ReadDiagSqlState(SQL_HANDLE_DESC, ird1));
                Assert.Equal(SQL_ERROR, Api.SQLSetDescFieldW(ird1, 1, SQL_DESC_TYPE, (void*)SQL_INTEGER, 0));
                Assert.Equal("HY016", ReadDiagSqlState(SQL_HANDLE_DESC, ird1));
                Assert.Equal(SQL_ERROR, Api.SQLSetDescRec(ird1, 1, SQL_INTEGER, 0, 4, 10, 0, null, null, null));
                Assert.Equal("HY016", ReadDiagSqlState(SQL_HANDLE_DESC, ird1));
                Assert.Equal(SQL_ERROR, Api.SQLCopyDesc(ard1, ird1));
                Assert.Equal("HY016", ReadDiagSqlState(SQL_HANDLE_DESC, ird1));

                // IRD header pointers (SQL_DESC_ARRAY_STATUS_PTR / SQL_DESC_ROWS_PROCESSED_PTR) ARE settable via StmtAttr & DescField.
                ushort* rowStatusArr = stackalloc ushort[2];
                nuint rowsFetched = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt1, SQL_ATTR_ROW_STATUS_PTR, rowStatusArr, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt1, SQL_ATTR_ROWS_FETCHED_PTR, &rowsFetched, 0));
                nint readStatusPtr = 0, readFetchedPtr = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(ird1, 0, SQL_DESC_ARRAY_STATUS_PTR, &readStatusPtr, 0, null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(ird1, 0, SQL_DESC_ROWS_PROCESSED_PTR, &readFetchedPtr, 0, null));
                Assert.Equal((nint)rowStatusArr, readStatusPtr);
                Assert.Equal((nint)(&rowsFetched), readFetchedPtr);

                // Allocate connection-owned explicit descriptor on DBC1 (SQL_DESC_ALLOC_USER).
                nint hExplicit = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DESC, hDbc1, &hExplicit));
                short explicitAllocType = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(hExplicit, 0, SQL_DESC_ALLOC_TYPE, &explicitAllocType, 0, null));
                Assert.Equal(SQL_DESC_ALLOC_USER, explicitAllocType);

                // Associate explicit descriptor with BOTH stmt1 and stmt2 on DBC1.
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt1, SQL_ATTR_APP_ROW_DESC, (void*)hExplicit, SQL_IS_POINTER));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt2, SQL_ATTR_APP_ROW_DESC, (void*)hExplicit, SQL_IS_POINTER));

                // Cross-connection descriptor association (stmt on DBC2 using explicit desc from DBC1) refuses with HY024.
                Assert.Equal(SQL_ERROR, Api.SQLSetStmtAttrW(hStmtOtherConn, SQL_ATTR_APP_ROW_DESC, (void*)hExplicit, SQL_IS_POINTER));
                Assert.Equal("HY024", ReadDiagSqlState(SQL_HANDLE_STMT, hStmtOtherConn));

                // Associating another statement's automatic descriptor refuses with HY017.
                Assert.Equal(SQL_ERROR, Api.SQLSetStmtAttrW(hStmt2, SQL_ATTR_APP_ROW_DESC, (void*)ard1, SQL_IS_POINTER));
                Assert.Equal("HY017", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt2));

                // Shared edits on stmt1/explicit descriptor immediately appear on stmt2 and advance descriptor Generation.
                Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_DESC, hExplicit, out OdbcDescriptorHandle? explicitObj) && explicitObj is not null);
                long genBefore = explicitObj.Generation;
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt1, SQL_ATTR_ROW_ARRAY_SIZE, (void*)4, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt1, SQL_ATTR_ROW_BIND_TYPE, (void*)32, 0));

                nuint arraySize2 = 0;
                uint bindType2 = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt2, SQL_ATTR_ROW_ARRAY_SIZE, &arraySize2, 0, null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt2, SQL_ATTR_ROW_BIND_TYPE, &bindType2, 0, null));
                Assert.Equal((nuint)4, arraySize2);
                Assert.Equal(32u, bindType2);
                Assert.True(explicitObj.Generation > genBefore);

                // Captured immutable binding plan preserves old generation while later edits advance Generation.
                OdbcBindingPlanSnapshot snap1 = explicitObj.CaptureBindingPlan();
                Assert.Equal((nuint)4, snap1.ArraySize);
                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescFieldW(hExplicit, 0, SQL_DESC_ARRAY_SIZE, (void*)8, 0));
                OdbcBindingPlanSnapshot snap2 = explicitObj.CaptureBindingPlan();
                Assert.Equal((nuint)4, snap1.ArraySize);
                Assert.Equal((nuint)8, snap2.ArraySize);
                Assert.True(snap2.Generation > snap1.Generation);

                // SQLCopyDesc copies header + records deeply (even across connections!) without overwriting target AllocType.
                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescRec(hExplicit, 1, SQL_C_SLONG, 0, 4, 10, 0, (void*)0x1000, (nint*)0x2000, (nint*)0x3000));
                nint otherArd = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmtOtherConn, SQL_ATTR_APP_ROW_DESC, &otherArd, sizeof(nint), null));
                Assert.Equal(SQL_SUCCESS, Api.SQLCopyDesc(hExplicit, otherArd));

                short copiedCount = 0, copiedAlloc = 0, copiedType = 0;
                nuint copiedArraySize = 0;
                nint copiedDataPtr = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(otherArd, 0, SQL_DESC_COUNT, &copiedCount, 0, null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(otherArd, 0, SQL_DESC_ALLOC_TYPE, &copiedAlloc, 0, null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(otherArd, 0, SQL_DESC_ARRAY_SIZE, &copiedArraySize, 0, null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(otherArd, 1, SQL_DESC_TYPE, &copiedType, 0, null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(otherArd, 1, SQL_DESC_DATA_PTR, &copiedDataPtr, 0, null));
                Assert.Equal((short)1, copiedCount);
                Assert.Equal(SQL_DESC_ALLOC_AUTO, copiedAlloc);
                Assert.Equal((nuint)8, copiedArraySize);
                Assert.Equal(SQL_C_SLONG, copiedType);
                Assert.Equal((nint)0x1000, copiedDataPtr);

                // Reverting stmt1 via SQL_NULL_HANDLE restores stmt1's original implicit ARD.
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt1, SQL_ATTR_APP_ROW_DESC, (void*)SQL_NULL_HANDLE, SQL_IS_POINTER));
                nint activeArd1 = 0, activeArd2 = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt1, SQL_ATTR_APP_ROW_DESC, &activeArd1, sizeof(nint), null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt2, SQL_ATTR_APP_ROW_DESC, &activeArd2, sizeof(nint), null));
                Assert.Equal(ard1, activeArd1);
                Assert.Equal(hExplicit, activeArd2);

                // Freeing hExplicit automatically reverts stmt2 back to stmt2's original implicit ARD.
                Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_STMT, hStmt2, out OdbcStatementHandle? stmt2Obj) && stmt2Obj is not null);
                nint implicitArd2 = stmt2Obj.ImplicitArd.HandleValue;
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_DESC, hExplicit));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt2, SQL_ATTR_APP_ROW_DESC, &activeArd2, sizeof(nint), null));
                Assert.Equal(implicitArd2, activeArd2);

                Assert.Equal(SQL_SUCCESS, Api.SQLDisconnect(hDbc1));
                Assert.Equal(SQL_SUCCESS, Api.SQLDisconnect(hDbc2));
            }
            finally
            {
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc1));
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc2));
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_ENV, hEnv));
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void OdbcDesc_type_concise_type_consistency_and_GetDescRecW_SetDescRec_roundtrip()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-descrec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "v2.accdb", OleDbV2AccdbSha);
            (nint hEnv, nint hDbc) = AllocEnvAndDbc();
            try
            {
                Assert.Equal(SQL_SUCCESS, DriverConnect(hDbc, $"DBQ={{{accdbPath}}};", out _));
                nint hDesc = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DESC, hDbc, &hDesc));

                // Set record 1 via SQL_DESC_CONCISE_TYPE = SQL_TYPE_TIMESTAMP -> synchronizes TYPE=SQL_DATETIME & SUBCODE=3.
                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescFieldW(hDesc, 1, SQL_DESC_CONCISE_TYPE, (void*)SQL_TYPE_TIMESTAMP, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescFieldW(hDesc, 1, SQL_DESC_DATA_PTR, (void*)0x4000, 0));

                short verboseType = 0, conciseType = 0, subCode = 0;
                nint octLen = 0, dataPtr = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(hDesc, 1, SQL_DESC_TYPE, &verboseType, 0, null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(hDesc, 1, SQL_DESC_CONCISE_TYPE, &conciseType, 0, null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(hDesc, 1, SQL_DESC_DATETIME_INTERVAL_CODE, &subCode, 0, null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(hDesc, 1, SQL_DESC_OCTET_LENGTH, &octLen, 0, null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(hDesc, 1, SQL_DESC_DATA_PTR, &dataPtr, 0, null));
                Assert.Equal(SQL_DATETIME, verboseType);
                Assert.Equal(SQL_TYPE_TIMESTAMP, conciseType);
                Assert.Equal(SQL_CODE_TIMESTAMP, subCode);
                Assert.Equal((nint)16, octLen);
                Assert.Equal((nint)0x4000, dataPtr);

                // Changing SQL_DESC_TYPE updates SQL_DESC_CONCISE_TYPE, resets dependent fields, and unbinds SQL_DESC_DATA_PTR!
                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescFieldW(hDesc, 1, SQL_DESC_TYPE, (void*)SQL_INTEGER, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(hDesc, 1, SQL_DESC_CONCISE_TYPE, &conciseType, 0, null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(hDesc, 1, SQL_DESC_DATETIME_INTERVAL_CODE, &subCode, 0, null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(hDesc, 1, SQL_DESC_OCTET_LENGTH, &octLen, 0, null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(hDesc, 1, SQL_DESC_DATA_PTR, &dataPtr, 0, null));
                Assert.Equal(SQL_INTEGER, conciseType);
                Assert.Equal((short)0, subCode);
                Assert.Equal((nint)4, octLen);
                Assert.Equal(0, dataPtr);

                // Setting inconsistent DATETIME_INTERVAL_CODE on SQL_INTEGER fails HY021.
                Assert.Equal(SQL_ERROR, Api.SQLSetDescFieldW(hDesc, 1, SQL_DESC_DATETIME_INTERVAL_CODE, (void*)SQL_CODE_DATE, 0));
                Assert.Equal("HY021", ReadDiagSqlState(SQL_HANDLE_DESC, hDesc));

                // Setting SQL_DESC_TYPE = SQL_DATETIME then SQL_DESC_DATETIME_INTERVAL_CODE = SQL_CODE_DATE derives SQL_TYPE_DATE.
                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescFieldW(hDesc, 1, SQL_DESC_TYPE, (void*)SQL_DATETIME, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(hDesc, 1, SQL_DESC_CONCISE_TYPE, &conciseType, 0, null));
                Assert.Equal(SQL_UNKNOWN_TYPE, conciseType);
                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescFieldW(hDesc, 1, SQL_DESC_DATETIME_INTERVAL_CODE, (void*)SQL_CODE_DATE, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(hDesc, 1, SQL_DESC_CONCISE_TYPE, &conciseType, 0, null));
                Assert.Equal(SQL_TYPE_DATE, conciseType);

                // SQL_DESC_NAME <-> SQL_DESC_UNNAMED synchronization + SQLGetDescRecW character-unit truncation.
                fixed (char* pName = "CustomerOrderTotal")
                {
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetDescFieldW(hDesc, 1, SQL_DESC_NAME, pName, SQL_NTS));
                }
                short unnamed = -1;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(hDesc, 1, SQL_DESC_UNNAMED, &unnamed, 0, null));
                Assert.Equal(SQL_NAMED, unnamed);

                // Setting SQL_DESC_UNNAMED = SQL_NAMED directly fails HY092; SQL_UNNAMED clears name.
                Assert.Equal(SQL_ERROR, Api.SQLSetDescFieldW(hDesc, 1, SQL_DESC_UNNAMED, (void*)SQL_NAMED, 0));
                Assert.Equal("HY092", ReadDiagSqlState(SQL_HANDLE_DESC, hDesc));

                // SQLGetDescRecW with small character buffer (5 chars -> 4 chars + NUL) returns SQL_SUCCESS_WITH_INFO + 01004.
                ushort* shortName = stackalloc ushort[5];
                short outChars = 0, outType = 0, outSub = 0, outPrec = 0, outScale = 0, outNull = 0;
                nint outLen = 0;
                Assert.Equal(
                    SQL_SUCCESS_WITH_INFO,
                    Api.SQLGetDescRecW(hDesc, 1, shortName, 5, &outChars, &outType, &outSub, &outLen, &outPrec, &outScale, &outNull));
                Assert.Equal("Cust", new string((char*)shortName));
                Assert.Equal((short)"CustomerOrderTotal".Length, outChars);
                Assert.Equal(SQL_DATETIME, outType);
                Assert.Equal(SQL_CODE_DATE, outSub);
                Assert.Equal("01004", ReadDiagSqlState(SQL_HANDLE_DESC, hDesc));

                // SQLGetDescRecW for RecNumber > Count returns SQL_NO_DATA; RecNumber <= 0 returns 07009.
                Assert.Equal(SQL_NO_DATA, Api.SQLGetDescRecW(hDesc, 2, null, 0, null, null, null, null, null, null, null));
                Assert.Equal(SQL_ERROR, Api.SQLGetDescRecW(hDesc, 0, null, 0, null, null, null, null, null, null, null));
                Assert.Equal("07009", ReadDiagSqlState(SQL_HANDLE_DESC, hDesc));

                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescFieldW(hDesc, 1, SQL_DESC_UNNAMED, (void*)SQL_UNNAMED, 0));
                int nameBytes = -1;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(hDesc, 1, SQL_DESC_NAME, null, 0, &nameBytes));
                Assert.Equal(0, nameBytes);

                Assert.Equal(SQL_SUCCESS, Api.SQLDisconnect(hDbc));
            }
            finally
            {
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc));
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_ENV, hEnv));
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 4. ODBC-DIAG: Nonposting reads, truncation units, multi-record ranking, clearing
    // -------------------------------------------------------------------------

    [Fact]
    public void OdbcDiag_nonposting_reads_truncation_guards_ranking_and_clear_on_next_call()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-diag-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "v2.accdb", OleDbV2AccdbSha);
            (nint hEnv, nint hDbc) = AllocEnvAndDbc();
            try
            {
                Assert.Equal(SQL_SUCCESS, DriverConnect(hDbc, $"DBQ={{{accdbPath}}};", out _));
                nint hStmt = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc, &hStmt));
                Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmtObj) && stmtObj is not null);

                // Post multiple records deliberately out of order to verify ODBC 3.8 multi-record ranking:
                // warning first, then row 2 error, then row 1 col 3 error, then row 1 col 1 error.
                stmtObj.Diagnostics.Clear();
                stmtObj.Diagnostics.RowCount = 5;
                stmtObj.Diagnostics.CursorRowCount = 12;
                stmtObj.Diagnostics.DynamicFunction = "SELECT CURSOR";
                stmtObj.Diagnostics.PostWarning("01004", 10, "Right truncated warning.", rowNumber: 1, columnNumber: 1);
                stmtObj.Diagnostics.PostError("22018", 20, "Row 2 conversion error.", rowNumber: 2, columnNumber: 1);
                stmtObj.Diagnostics.PostError("22003", 30, "Row 1 col 3 overflow.", rowNumber: 1, columnNumber: 3);
                stmtObj.Diagnostics.PostError("22001", 40, "Row 1 col 1 string truncation error.", rowNumber: 1, columnNumber: 1);

                // Header fields via SQLGetDiagFieldW (8-byte SQLLEN for ROW_COUNT & CURSOR_ROW_COUNT).
                int diagCount = 0;
                short retCode = 0;
                nint rowCount = 0;
                nint cursorRowCount = 0;
                short fieldLen = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 0, SQL_DIAG_NUMBER, &diagCount, 0, &fieldLen));
                Assert.Equal(4, diagCount);
                Assert.Equal(sizeof(int), fieldLen);

                Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 0, SQL_DIAG_RETURNCODE, &retCode, 0, &fieldLen));
                Assert.Equal(SQL_ERROR, retCode);

                Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 0, SQL_DIAG_ROW_COUNT, &rowCount, 0, &fieldLen));
                Assert.Equal((nint)5, rowCount);
                Assert.Equal((short)8, fieldLen);

                Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 0, SQL_DIAG_CURSOR_ROW_COUNT, &cursorRowCount, 0, &fieldLen));
                Assert.Equal((nint)12, cursorRowCount);
                Assert.Equal((short)8, fieldLen);

                ushort* dynFunc = stackalloc ushort[32];
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 0, SQL_DIAG_DYNAMIC_FUNCTION, dynFunc, (short)(32 * sizeof(ushort)), &fieldLen));
                Assert.Equal("SELECT CURSOR", new string((char*)dynFunc, 0, fieldLen / sizeof(ushort)));

                // Verify exact ranked order:
                // 1: 22001 (row 1, col 1) -> 2: 22003 (row 1, col 3) -> 3: 22018 (row 2, col 1) -> 4: 01004 (warning)
                Assert.Equal("22001", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt, 1));
                Assert.Equal("22003", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt, 2));
                Assert.Equal("22018", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt, 3));
                Assert.Equal("01004", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt, 4));

                // Verify SQL_DIAG_ROW_NUMBER (8 bytes), SQL_DIAG_COLUMN_NUMBER (4 bytes), CLASS_ORIGIN, SUBCLASS_ORIGIN.
                nint recRow = 0;
                int recCol = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 2, SQL_DIAG_ROW_NUMBER, &recRow, 0, &fieldLen));
                Assert.Equal((nint)1, recRow);
                Assert.Equal((short)8, fieldLen);
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 2, SQL_DIAG_COLUMN_NUMBER, &recCol, 0, &fieldLen));
                Assert.Equal(3, recCol);
                Assert.Equal((short)4, fieldLen);

                ushort* originBuf = stackalloc ushort[32];
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 1, SQL_DIAG_CLASS_ORIGIN, originBuf, 64, &fieldLen));
                Assert.Equal("ISO 9075", new string((char*)originBuf, 0, fieldLen / sizeof(ushort)));

                // Truncation in SQLGetDiagRecW (character units) with canary guard past BufferLength!
                ushort* guarded = stackalloc ushort[16];
                for (int i = 0; i < 16; i++)
                {
                    guarded[i] = 0xBEEF;
                }
                ushort* stateOut = stackalloc ushort[6];
                int nativeOut = 0;
                short fullChars = 0;
                Assert.Equal(SQL_SUCCESS_WITH_INFO, Api.SQLGetDiagRecW(SQL_HANDLE_STMT, hStmt, 1, stateOut, &nativeOut, guarded, 10, &fullChars));
                Assert.Equal(0, guarded[9]); // NUL terminator at index BufferLength - 1
                for (int i = 10; i < 16; i++)
                {
                    Assert.Equal((ushort)0xBEEF, guarded[i]); // Zero overrun past BufferLength!
                }
                Assert.True(fullChars > 10);

                // Truncation in SQLGetDiagFieldW (byte units) returns SQL_SUCCESS_WITH_INFO + exact full byte count.
                short fullMsgBytes = 0;
                Assert.Equal(SQL_SUCCESS_WITH_INFO, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 1, SQL_DIAG_MESSAGE_TEXT, guarded, 12, &fullMsgBytes));
                Assert.Equal((short)(fullChars * sizeof(ushort)), fullMsgBytes);

                // Nonposting guarantee: failing/out-of-range/truncating diagnostic reads NEVER clear or post records!
                Assert.Equal(SQL_ERROR, Api.SQLGetDiagRecW(SQL_HANDLE_STMT, hStmt, 0, null, null, null, 0, null));
                Assert.Equal(SQL_ERROR, Api.SQLGetDiagRecW(SQL_HANDLE_STMT, hStmt, -1, null, null, null, 0, null));
                Assert.Equal(SQL_NO_DATA, Api.SQLGetDiagRecW(SQL_HANDLE_STMT, hStmt, 5, null, null, null, 0, null));
                Assert.Equal(SQL_ERROR, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 0, 9999, null, 0, null));
                Assert.Equal(SQL_INVALID_HANDLE, Api.SQLGetDiagRecW(SQL_HANDLE_STMT, 0, 1, null, null, null, 0, null));
                Assert.Equal(SQL_INVALID_HANDLE, Api.SQLGetDiagFieldW(SQL_HANDLE_ENV, hStmt, 0, SQL_DIAG_NUMBER, &diagCount, 0, null));

                // All 4 original records are still completely intact after all the diagnostic calls above!
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 0, SQL_DIAG_NUMBER, &diagCount, 0, null));
                Assert.Equal(4, diagCount);
                Assert.Equal("22001", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt, 1));

                // Next non-diagnostic call on the same handle clears prior diagnostics completely.
                uint cursorType = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt, SQL_ATTR_CURSOR_TYPE, &cursorType, 0, null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 0, SQL_DIAG_NUMBER, &diagCount, 0, null));
                Assert.Equal(0, diagCount);
                Assert.Equal(SQL_NO_DATA, Api.SQLGetDiagRecW(SQL_HANDLE_STMT, hStmt, 1, null, null, null, 0, null));

                Assert.Equal(SQL_SUCCESS, Api.SQLDisconnect(hDbc));
            }
            finally
            {
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc));
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_ENV, hEnv));
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void OdbcEdgeCases_ConnStr_escaping_Apd_sharing_interval_desc_and_connect_attr_rules()
    {
        // Connection string brace-escaping (}}) and first-wins duplicate key precedence.
        Assert.True(OdbcConnectionString.TryParse(
            "Driver={CalcDb ODBC Driver};Pwd={pa}}ss;1};DBQ=C:\\first.accdb;DBQ=C:\\second.accdb;ReadOnly=true;",
            out OdbcConnectionString? parsed,
            out string? parseErr));
        Assert.Null(parseErr);
        Assert.NotNull(parsed);
        Assert.Equal("pa}ss;1", parsed!.Password);
        Assert.Equal("C:\\first.accdb", parsed.Dbq);
        Assert.True(parsed.ReadOnly);

        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-edge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "v2.accdb", OleDbV2AccdbSha);
            (nint hEnv, nint hDbc) = AllocEnvAndDbc();
            try
            {
                // Pre-connect attributes.
                Assert.Equal(SQL_SUCCESS, Api.SQLSetConnectAttrW(hDbc, SQL_ATTR_ACCESS_MODE, (void*)SQL_MODE_READ_ONLY, 0));
                Assert.Equal(SQL_ERROR, Api.SQLSetConnectAttrW(hDbc, SQL_ATTR_AUTO_IPD, (void*)SQL_TRUE, 0));
                Assert.Equal("HY092", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));
                Assert.Equal(SQL_ERROR, Api.SQLSetConnectAttrW(hDbc, SQL_ATTR_ANSI_APP, (void*)1, 0));
                Assert.Equal("HYC00", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));

                Assert.Equal(SQL_SUCCESS, DriverConnect(hDbc, $"DBQ={{{accdbPath}}};", out _));

                // Post-connect SQL_ATTR_ACCESS_MODE refuses HY011; SQL_ATTR_CURRENT_CATALOG reads full and truncates cleanly.
                Assert.Equal(SQL_ERROR, Api.SQLSetConnectAttrW(hDbc, SQL_ATTR_ACCESS_MODE, (void*)SQL_MODE_READ_WRITE, 0));
                Assert.Equal("HY011", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));

                ushort* catBuf = stackalloc ushort[4]; // 8 bytes -> 3 chars + NUL
                int catBytes = 0;
                Assert.Equal(SQL_SUCCESS_WITH_INFO, Api.SQLGetConnectAttrW(hDbc, SQL_ATTR_CURRENT_CATALOG, catBuf, 8, &catBytes));
                Assert.Equal(Path.GetFullPath(accdbPath).Length * sizeof(ushort), catBytes);
                Assert.Equal("01004", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));

                // Shared explicit APD across two statements + passing ImplicitApd to APP_ROW_DESC (HY017) + SQL_INTERVAL consistency.
                nint hStmt1 = 0, hStmt2 = 0, hExpApd = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc, &hStmt1));
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc, &hStmt2));
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DESC, hDbc, &hExpApd));

                nint impApd1 = 0, impApd2 = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt1, SQL_ATTR_APP_PARAM_DESC, &impApd1, sizeof(nint), null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt2, SQL_ATTR_APP_PARAM_DESC, &impApd2, sizeof(nint), null));

                // Own ImplicitApd cannot be passed as APP_ROW_DESC (HY017).
                Assert.Equal(SQL_ERROR, Api.SQLSetStmtAttrW(hStmt1, SQL_ATTR_APP_ROW_DESC, (void*)impApd1, SQL_IS_POINTER));
                Assert.Equal("HY017", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt1));

                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt1, SQL_ATTR_APP_PARAM_DESC, (void*)hExpApd, SQL_IS_POINTER));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt2, SQL_ATTR_APP_PARAM_DESC, (void*)hExpApd, SQL_IS_POINTER));
                // SQL_ATTR_PARAMSET_SIZE > 1 refuses HYC00 (native 106) per sealed r-odbc-1-dm/odbc-txn-cancel-and-dml-accdb.
                Assert.Equal(SQL_ERROR, Api.SQLSetStmtAttrW(hStmt1, SQL_ATTR_PARAMSET_SIZE, (void*)3, 0));
                Assert.Equal("HYC00", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt1));

                Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt1, SQL_ATTR_PARAM_BIND_TYPE, (void*)64, 0));
                uint paramBindType2 = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt2, SQL_ATTR_PARAM_BIND_TYPE, &paramBindType2, 0, null));
                Assert.Equal(64u, paramBindType2);

                // SQL_INTERVAL + SQL_CODE_YEAR_TO_MONTH -> SQL_INTERVAL_YEAR_TO_MONTH (107).
                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescFieldW(hExpApd, 1, SQL_DESC_TYPE, (void*)SQL_INTERVAL, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescFieldW(hExpApd, 1, SQL_DESC_DATETIME_INTERVAL_CODE, (void*)SQL_CODE_YEAR_TO_MONTH, 0));
                short conciseInterval = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(hExpApd, 1, SQL_DESC_CONCISE_TYPE, &conciseInterval, 0, null));
                Assert.Equal((short)107, conciseInterval);

                // Freeing explicit APD reverts both statements to their original implicit APDs.
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_DESC, hExpApd));
                nint activeApd1 = 0, activeApd2 = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt1, SQL_ATTR_APP_PARAM_DESC, &activeApd1, sizeof(nint), null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt2, SQL_ATTR_APP_PARAM_DESC, &activeApd2, sizeof(nint), null));
                Assert.Equal(impApd1, activeApd1);
                Assert.Equal(impApd2, activeApd2);

                // SQLDisconnect in InManualTransaction -> 25000; in Unresolved -> HY010; back to Connected -> succeeds.
                Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_DBC, hDbc, out OdbcConnectionHandle? dbcObj) && dbcObj is not null);
                dbcObj.State = OdbcConnectionState.InManualTransaction;
                Assert.Equal(SQL_ERROR, Api.SQLDisconnect(hDbc));
                Assert.Equal("25000", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));

                dbcObj.State = OdbcConnectionState.Unresolved;
                Assert.Equal(SQL_ERROR, Api.SQLDisconnect(hDbc));
                Assert.Equal("HY010", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));

                dbcObj.State = OdbcConnectionState.Connected;
                Assert.Equal(SQL_SUCCESS, Api.SQLDisconnect(hDbc));
            }
            finally
            {
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc));
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_ENV, hEnv));
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void OdbcGate4Hardening_atomic_desc_validation_diag_header_clear_x64_narrowing_and_capability_honesty()
    {
        // Finding 9: ODBC 3.8 brace-escaping includes [], =, ?, *, !, @.
        Assert.True(OdbcConnectionString.TryParse("DBQ={C:\\data[1]=a\\test.accdb};", out OdbcConnectionString? specialCs, out _));
        string formatted = specialCs!.FormatCompleted("C:\\data[1]=a\\test.accdb", effectiveReadOnly: false);
        Assert.Contains("DBQ={C:\\data[1]=a\\test.accdb};", formatted, StringComparison.Ordinal);

        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-odbc-g4-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "v2.accdb", OleDbV2AccdbSha);

            // Finding 3: 64-bit ValuePtr with garbage high bits is rejected (HY024), never silently truncated.
            nint hEnv = 0;
            Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_ENV, SQL_NULL_HANDLE, &hEnv));
            Assert.Equal(SQL_ERROR, Api.SQLSetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, (void*)unchecked((nint)0x0000_0001_0000_0003L), 0));
            Assert.Equal("HY024", ReadDiagSqlState(SQL_HANDLE_ENV, hEnv));
            Assert.Equal(SQL_SUCCESS, Api.SQLSetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, (void*)SQL_OV_ODBC3_80, 0));

            nint hDbc = 0;
            Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DBC, hEnv, &hDbc));
            try
            {
                Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_DBC, hDbc, out OdbcConnectionHandle? dbcObj) && dbcObj is not null);

                // Finding 5: capability honesty — manual txn and SQL_TXN_READ_COMMITTED are now admitted (p2bs),
                // while unsupported isolation levels (e.g. SQL_TXN_SERIALIZABLE) refuse honestly with HYC00.
                Assert.Equal(SQL_SUCCESS, Api.SQLSetConnectAttrW(hDbc, SQL_ATTR_AUTOCOMMIT, (void*)SQL_AUTOCOMMIT_OFF, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetConnectAttrW(hDbc, SQL_ATTR_AUTOCOMMIT, (void*)SQL_AUTOCOMMIT_ON, 0));

                Assert.Equal(SQL_SUCCESS, Api.SQLSetConnectAttrW(hDbc, SQL_ATTR_TXN_ISOLATION, (void*)SQL_TXN_READ_COMMITTED, 0));
                Assert.Equal(SQL_ERROR, Api.SQLSetConnectAttrW(hDbc, SQL_ATTR_TXN_ISOLATION, (void*)SQL_TXN_SERIALIZABLE, 0));
                Assert.Equal("HYC00", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));
                Assert.Null(dbcObj.LastRefusalReason);

                // Finding 6: SQL_API_ALL_FUNCTIONS populates 100-element array and clears LastRefusalReason.
                ushort* all100 = stackalloc ushort[SQL_API_ALL_FUNCTIONS_SIZE];
                for (int i = 0; i < SQL_API_ALL_FUNCTIONS_SIZE; i++)
                {
                    all100[i] = 0x5555;
                }
                Assert.Equal(SQL_SUCCESS, Api.SQLGetFunctions(hDbc, SQL_API_ALL_FUNCTIONS, all100));
                Assert.Null(dbcObj.LastRefusalReason);
                Assert.Equal((ushort)SQL_TRUE, all100[SQL_API_SQLCONNECT]);
                Assert.Equal((ushort)SQL_TRUE, all100[SQL_API_SQLGETINFO]);
                Assert.Equal((ushort)SQL_TRUE, all100[SQL_API_SQLFETCH]);
                Assert.Equal((ushort)SQL_TRUE, all100[SQL_API_SQLCANCEL]);
                Assert.Equal((ushort)SQL_TRUE, all100[SQL_API_SQLSETPOS]);
                Assert.Equal((ushort)SQL_TRUE, all100[SQL_API_SQLTABLES]);
                Assert.Equal((ushort)SQL_FALSE, all100[SQL_API_SQLPRIMARYKEYS]);
                Assert.Equal((ushort)SQL_FALSE, all100[SQL_API_SQLFOREIGNKEYS]);
                Assert.Equal((ushort)SQL_FALSE, all100[SQL_API_SQLBULKOPERATIONS]);
                Assert.Equal((ushort)SQL_FALSE, all100[0]);

                // Finding 8: SQLGetDiagFieldW with Count == 0 still returns SQL_ERROR on invalid field ID,
                // STMT-only field on non-STMT handle, or negative BufferLength (never masked as SQL_NO_DATA).
                Assert.Equal(0, dbcObj.Diagnostics.Count);
                Assert.Equal(SQL_ERROR, Api.SQLGetDiagFieldW(SQL_HANDLE_DBC, hDbc, 1, 9999, null, 0, null));
                Assert.Equal(SQL_ERROR, Api.SQLGetDiagFieldW(SQL_HANDLE_DBC, hDbc, 1, SQL_DIAG_ROW_NUMBER, null, 0, null));
                Assert.Equal(SQL_ERROR, Api.SQLGetDiagFieldW(SQL_HANDLE_DBC, hDbc, 1, SQL_DIAG_MESSAGE_TEXT, null, -1, null));
                Assert.Equal(SQL_NO_DATA, Api.SQLGetDiagFieldW(SQL_HANDLE_DBC, hDbc, 1, SQL_DIAG_MESSAGE_TEXT, null, 0, null));

                // Finding 10: ReadOnly=1 in SQLDriverConnectW does not permanently clobber pre-connect AccessMode.
                Assert.Equal(SQL_SUCCESS, DriverConnect(hDbc, $"DBQ={{{accdbPath}}};ReadOnly=1;", out _));
                uint effMode = 99;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetConnectAttrW(hDbc, SQL_ATTR_ACCESS_MODE, &effMode, 0, null));
                Assert.Equal(SQL_MODE_READ_ONLY, effMode);

                nint hStmt = 0;
                nint hDesc = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc, &hStmt));
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DESC, hDbc, &hDesc));
                Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmtObj) && stmtObj is not null);
                Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_DESC, hDesc, out OdbcDescriptorHandle? descObj) && descObj is not null);

                // Finding 1 & Finding 3: failing SQLSetDescFieldW / SQLSetDescRec does NOT expand Count, bump Generation, or clobber existing record.
                long gen0 = descObj.Generation;
                Assert.Equal((short)0, descObj.Count);
                Assert.Equal(SQL_ERROR, Api.SQLSetDescFieldW(hDesc, 5, SQL_DESC_TYPE, (void*)unchecked((nint)0x0001_0004L), 0));
                Assert.Equal("HY021", ReadDiagSqlState(SQL_HANDLE_DESC, hDesc));
                Assert.Equal((short)0, descObj.Count);
                Assert.Equal(gen0, descObj.Generation);

                Assert.Equal(SQL_ERROR, Api.SQLSetDescRec(hDesc, 4, SQL_DATETIME, 999, 16, 0, 0, null, null, null));
                Assert.Equal("HY021", ReadDiagSqlState(SQL_HANDLE_DESC, hDesc));
                Assert.Equal((short)0, descObj.Count);
                Assert.Equal(gen0, descObj.Generation);

                // Finding 4: editing LENGTH/PRECISION/SCALE/RADIX unbinds DATA_PTR; incomplete DATETIME refuses non-null DATA_PTR (HY021).
                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescRec(hDesc, 1, SQL_INTEGER, 0, 4, 10, 0, (void*)0x5000, null, null));
                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescFieldW(hDesc, 1, SQL_DESC_PRECISION, (void*)12, 0));
                nint dp = -1;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDescFieldW(hDesc, 1, SQL_DESC_DATA_PTR, &dp, 0, null));
                Assert.Equal(0, dp);

                Assert.Equal(SQL_SUCCESS, Api.SQLSetDescFieldW(hDesc, 1, SQL_DESC_TYPE, (void*)SQL_DATETIME, 0));
                Assert.Equal(SQL_ERROR, Api.SQLSetDescFieldW(hDesc, 1, SQL_DESC_DATA_PTR, (void*)0x6000, 0));
                Assert.Equal("HY021", ReadDiagSqlState(SQL_HANDLE_DESC, hDesc));

                // Finding 5: SQL_ATTR_ENABLE_AUTO_IPD = TRUE -> HYC00; SQL_ATTR_SIMULATE_CURSOR validates 0..2 & CursorOpen.
                Assert.Equal(SQL_ERROR, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_ENABLE_AUTO_IPD, (void*)SQL_TRUE, 0));
                Assert.Equal("HYC00", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal("NotModelled.OdbcAutoIpd", stmtObj.LastRefusalReason);

                Assert.Equal(SQL_ERROR, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_SIMULATE_CURSOR, (void*)99, 0));
                Assert.Equal("HY024", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));

                // Finding 2: OdbcDiagnosticArea.Clear resets RowCount, CursorRowCount, DynamicFunction, DynamicFunctionCode.
                stmtObj.Diagnostics.RowCount = 7;
                stmtObj.Diagnostics.CursorRowCount = 9;
                stmtObj.Diagnostics.DynamicFunction = "INSERT";
                stmtObj.Diagnostics.DynamicFunctionCode = 50;
                uint ct = 0;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt, SQL_ATTR_CURSOR_TYPE, &ct, 0, null));
                nint clearedRows = -1, clearedCursorRows = -1;
                int clearedFnCode = -1;
                short dynLen = -1;
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 0, SQL_DIAG_ROW_COUNT, &clearedRows, 0, null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 0, SQL_DIAG_CURSOR_ROW_COUNT, &clearedCursorRows, 0, null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 0, SQL_DIAG_DYNAMIC_FUNCTION_CODE, &clearedFnCode, 0, null));
                Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 0, SQL_DIAG_DYNAMIC_FUNCTION, null, 0, &dynLen));
                Assert.Equal(0, clearedRows);
                Assert.Equal(0, clearedCursorRows);
                Assert.Equal(SQL_DIAG_UNKNOWN_STATEMENT, clearedFnCode);
                Assert.Equal((short)0, dynLen);

                // Finding 7 & Finding 10: SuspendedUnresolved blocks SQLGetStmtAttrW and SQLDisconnect (HY010) until retired.
                Assert.True(stmtObj.TryTransitionTo(OdbcStatementState.SuspendedUnresolved, out _, out _));
                Assert.Equal(SQL_ERROR, Api.SQLGetStmtAttrW(hStmt, SQL_ATTR_CURSOR_TYPE, &ct, 0, null));
                Assert.Equal("HY010", ReadDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal(SQL_ERROR, Api.SQLDisconnect(hDbc));
                Assert.Equal("HY010", ReadDiagSqlState(SQL_HANDLE_DBC, hDbc));

                Assert.True(stmtObj.TryTransitionTo(OdbcStatementState.Allocated, out _, out _));
                Assert.Equal(SQL_SUCCESS, Api.SQLDisconnect(hDbc));

                // After SQLDisconnect, AccessMode returns to the caller's configured pre-connect default (READ_WRITE).
                Assert.Equal(SQL_SUCCESS, Api.SQLGetConnectAttrW(hDbc, SQL_ATTR_ACCESS_MODE, &effMode, 0, null));
                Assert.Equal(SQL_MODE_READ_WRITE, effMode);
            }
            finally
            {
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc));
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_ENV, hEnv));
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
