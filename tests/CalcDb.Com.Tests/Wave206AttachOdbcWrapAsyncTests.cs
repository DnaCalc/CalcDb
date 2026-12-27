using System.Diagnostics;
using System.Text;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Catalog;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Odbc;
using CalcDb.Evidence;
using static CalcDb.Com.Odbc.OdbcAbiConstants;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 206 Track 2 regression tests covering:
/// <list type="bullet">
/// <item><c>BUG-ATTACHMENT-ROUNDTRIP</c> &amp; <c>BUG-ATTACHMENT-EXPORT</c> (<c>W-L3</c> / <c>R-COMPLEX-1</c>):
/// symmetric 64 MiB admission in <see cref="AttachmentBlobCodec.EncodeFromStream"/> &amp; DAO <c>LoadFromFile</c>,
/// plus clean separation of <see cref="FileMode.CreateNew"/> destination collisions (DAO 3839) from post-create
/// write/flush/close I/O failures (<c>NotModelled.AttachmentFileIo</c> + partial-file cleanup).</item>
/// <item><c>BUG-ODBC-ATTR-EFFECTS</c> (<c>W-L6</c> / <c>R-ODBC-1</c>): explicit <c>SQL_ERROR</c> / <c>HYC00</c>
/// (<c>NotModelled.OdbcStmtAttr*</c>) for non-default unimplemented ODBC statement attributes.</item>
/// <item><c>W-09/async-operation-semantics</c>: deterministic operation-progress signaling in
/// <see cref="MemoryRowSource"/> without a hardcoded 35 ms wall-clock sleep.</item>
/// </list>
/// </summary>
[Collection("AdoAsyncHooks")]
public sealed unsafe class Wave206AttachOdbcWrapAsyncTests : ComManagedTestBase
{
    private const string OleDbV2AccdbSha = "3616122cce29bd4b057713e17102cbcde53bad9f8f4f28fb479849313e87615e";

    private static readonly OdbcFunctionTable OdbcApi = OdbcExports.GetFunctionTable();

    // -------------------------------------------------------------------------
    // 1. BUG-ATTACHMENT-ROUNDTRIP & BUG-ATTACHMENT-EXPORT (W-L3 / R-COMPLEX-1)
    // -------------------------------------------------------------------------

    [Fact]
    public void DaoAttachment_LoadFromFile_refuses_file_exceeding_MaxDecompressedBytes_symmetrically()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(dbPath);
        Ok(Method(db, "Execute", "CREATE TABLE Docs (ID COUNTER CONSTRAINT PK_Docs PRIMARY KEY, Title TEXT(20))", 128));
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject td = Recover<DispatchObject>(Ok(Get(tdfs, "Item", "Docs")));
        Ok(Method(Recover<DispatchObject>(Ok(Get(td, "Fields"))), "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "Files", 101)))));
        Ok(Method(db, "Execute", "INSERT INTO Docs (Title) VALUES ('d1')", 128));

        // 20-byte ".txt" wrapper header + rawFile == MaxDecompressedBytes + 1 -> refused BEFORE reading/staging.
        const int txtHeaderLen = 20;
        string oversizedPath = TempPath(".txt");
        using (var fs = new FileStream(oversizedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            fs.SetLength(AttachmentBlobCodec.MaxDecompressedBytes - txtHeaderLen + 1L);
        }

        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM Docs", DbOpenDynaset)));
        Ok(Method(rs, "Edit"));
        ComplexChildRecordsetObject child = Recover<ComplexChildRecordsetObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "Item", "Files"))), "Value")));
        ComplexChildFieldObject fileData = Recover<ComplexChildFieldObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(child, "Fields"))), "Item", "FileData")));
        Ok(Method(child, "AddNew"));

        CallResult loadRes = Method(fileData, "LoadFromFile", oversizedPath);
        Assert.NotNull(loadRes.Failure);
        Assert.Equal(FailureKind.NotModelled, loadRes.Failure!.Kind);
        Assert.StartsWith("NotModelled.AttachmentBlobTooLarge:", loadRes.Failure.Description, StringComparison.Ordinal);

        Ok(Method(child, "CancelUpdate"));
        Ok(Method(rs, "CancelUpdate"));
        Ok(Method(rs, "Close"));
    }

    [Fact]
    public void DaoAttachment_SaveToFile_distinguishes_existing_file_collision_from_post_create_write_failure()
    {
        byte[] payload = Encoding.UTF8.GetBytes("Wave 206 attachment export payload");

        // 1. Genuine pre-existing destination via real SaveToFile -> DAO 3839 (0x800A0EFF), original untouched.
        string dbPath = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(dbPath);
        Ok(Method(db, "Execute", "CREATE TABLE Docs (ID COUNTER CONSTRAINT PK_Docs PRIMARY KEY, Title TEXT(20))", 128));
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject td = Recover<DispatchObject>(Ok(Get(tdfs, "Item", "Docs")));
        Ok(Method(Recover<DispatchObject>(Ok(Get(td, "Fields"))), "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "Files", 101)))));
        Ok(Method(db, "Execute", "INSERT INTO Docs (Title) VALUES ('d1')", 128));

        string srcFile = TempPath(".txt");
        File.WriteAllBytes(srcFile, payload);

        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM Docs", DbOpenDynaset)));
        Ok(Method(rs, "Edit"));
        ComplexChildRecordsetObject child = Recover<ComplexChildRecordsetObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "Item", "Files"))), "Value")));
        ComplexChildFieldObject fileData = Recover<ComplexChildFieldObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(child, "Fields"))), "Item", "FileData")));
        Ok(Method(child, "AddNew"));
        Ok(Method(fileData, "LoadFromFile", srcFile));
        Ok(Method(child, "Update"));
        Ok(Method(rs, "Update"));
        Ok(Method(rs, "Close"));

        DispatchObject rsRead = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM Docs", DbOpenSnapshot)));
        ComplexChildRecordsetObject childRead = Recover<ComplexChildRecordsetObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(rsRead, "Fields"))), "Item", "Files"))), "Value")));
        ComplexChildFieldObject fileDataRead = Recover<ComplexChildFieldObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(childRead, "Fields"))), "Item", "FileData")));

        string existingDest = TempPath(".txt");
        File.WriteAllText(existingDest, "keep-me-intact");
        CallResult existsRes = Method(fileDataRead, "SaveToFile", existingDest);
        Assert.NotNull(existsRes.Failure);
        Assert.Equal(FailureKind.Dao, existsRes.Failure!.Kind);
        Assert.Equal(unchecked((int)0x800A0EFF), existsRes.Failure.Scode);
        Assert.Equal("The specified file exists already.", existsRes.Failure.Description);
        Assert.Equal("keep-me-intact", File.ReadAllText(existingDest));

        // Real SaveToFile to a fresh destination succeeds with exact bytes.
        string okDest = TempPath(".txt");
        Ok(Method(fileDataRead, "SaveToFile", okDest));
        Assert.Equal(payload, File.ReadAllBytes(okDest));
        Ok(Method(rsRead, "Close"));

        // 2. Concurrent FileMode.CreateNew race collision -> DAO 3839 (0x800A0EFF), pre-existing file NOT deleted!
        string raceDest = TempPath(".txt");
        File.WriteAllText(raceDest, "peer-created");
        CallResult raceRes = ComplexChildRecordsetObject.WriteExportPayloadToFile(raceDest, payload);
        Assert.NotNull(raceRes.Failure);
        Assert.Equal(FailureKind.Dao, raceRes.Failure!.Kind);
        Assert.Equal(unchecked((int)0x800A0EFF), raceRes.Failure.Scode);
        Assert.Equal("peer-created", File.ReadAllText(raceDest));

        // 3. Post-create Write IOException -> NotModelled.AttachmentFileIo (NEVER DAO 3839!) and partial file cleaned up!
        string writeFailDest = TempPath(".txt");
        CallResult writeFailRes = ComplexChildRecordsetObject.WriteExportPayloadToFile(
            writeFailDest,
            payload,
            path => new FailingExportStream(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None), failOnWrite: true, failOnFlush: false, failOnDispose: false));
        Assert.NotNull(writeFailRes.Failure);
        Assert.Equal(FailureKind.NotModelled, writeFailRes.Failure!.Kind);
        Assert.StartsWith("NotModelled.AttachmentFileIo:", writeFailRes.Failure.Description, StringComparison.Ordinal);
        Assert.Contains("Simulated disk full", writeFailRes.Failure.Description, StringComparison.Ordinal);
        Assert.False(File.Exists(writeFailDest), "Partial destination file must be removed after a post-create write failure.");

        // 4. Post-create Flush IOException -> NotModelled.AttachmentFileIo (NEVER DAO 3839!) and partial file cleaned up!
        string flushFailDest = TempPath(".txt");
        CallResult flushFailRes = ComplexChildRecordsetObject.WriteExportPayloadToFile(
            flushFailDest,
            payload,
            path => new FailingExportStream(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None), failOnWrite: false, failOnFlush: true, failOnDispose: false));
        Assert.NotNull(flushFailRes.Failure);
        Assert.Equal(FailureKind.NotModelled, flushFailRes.Failure!.Kind);
        Assert.StartsWith("NotModelled.AttachmentFileIo:", flushFailRes.Failure.Description, StringComparison.Ordinal);
        Assert.False(File.Exists(flushFailDest), "Partial destination file must be removed after a post-create flush failure.");

        // 5. Post-create Dispose/Close IOException -> NotModelled.AttachmentFileIo (NEVER DAO 3839!) and partial file cleaned up!
        string closeFailDest = TempPath(".txt");
        CallResult closeFailRes = ComplexChildRecordsetObject.WriteExportPayloadToFile(
            closeFailDest,
            payload,
            path => new FailingExportStream(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None), failOnWrite: false, failOnFlush: false, failOnDispose: true));
        Assert.NotNull(closeFailRes.Failure);
        Assert.Equal(FailureKind.NotModelled, closeFailRes.Failure!.Kind);
        Assert.StartsWith("NotModelled.AttachmentFileIo:", closeFailRes.Failure.Description, StringComparison.Ordinal);
        Assert.False(File.Exists(closeFailDest), "Partial destination file must be removed after a post-create close failure.");
    }

    private sealed class FailingExportStream(FileStream inner, bool failOnWrite, bool failOnFlush, bool failOnDispose) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (failOnWrite)
            {
                // Write a partial byte first so the destination file genuinely exists and is non-empty on disk.
                inner.WriteByte(buffer[offset]);
                throw new IOException("Simulated disk full during Write");
            }
            inner.Write(buffer, offset, count);
        }

        public override void Flush()
        {
            if (failOnFlush)
            {
                throw new IOException("Simulated device error during Flush");
            }
            inner.Flush();
        }

        protected override void Dispose(bool disposing)
        {
            inner.Dispose();
            base.Dispose(disposing);
            if (disposing && failOnDispose)
            {
                throw new IOException("Simulated write-behind error during Close");
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    // -------------------------------------------------------------------------
    // 2. BUG-ODBC-ATTR-EFFECTS (W-L6 / R-ODBC-1)
    // -------------------------------------------------------------------------

    private static string ReadOdbcDiagSqlState(short handleType, nint handle, short recNumber = 1)
    {
        ushort* state = stackalloc ushort[6];
        ushort* msg = stackalloc ushort[256];
        int nativeError = 0;
        short msgLen = 0;
        short rc = OdbcApi.SQLGetDiagRecW(handleType, handle, recNumber, state, &nativeError, msg, 256, &msgLen);
        Assert.True(rc is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO, $"Expected diagnostic record {recNumber}, got rc={rc}.");
        return new string((char*)state, 0, 5);
    }

    [Fact]
    public void OdbcStmtAttr_accepts_supported_defaults_and_refuses_unimplemented_non_defaults_with_HYC00()
    {
        string accdbPath = TempPath(".accdb");
        File.WriteAllBytes(accdbPath, ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(OleDbV2AccdbSha));

        nint hEnv = 0;
        nint hDbc = 0;
        nint hStmt = 0;
        Assert.Equal(SQL_SUCCESS, OdbcApi.SQLAllocHandle(SQL_HANDLE_ENV, SQL_NULL_HANDLE, &hEnv));
        Assert.Equal(SQL_SUCCESS, OdbcApi.SQLSetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, (void*)SQL_OV_ODBC3_80, 0));
        Assert.Equal(SQL_SUCCESS, OdbcApi.SQLAllocHandle(SQL_HANDLE_DBC, hEnv, &hDbc));
        try
        {
            string connStr = $"DBQ={{{accdbPath}}};ReadOnly=1;";
            fixed (char* pIn = connStr)
            {
                short outLen = 0;
                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLDriverConnectW(hDbc, 0, (ushort*)pIn, (short)connStr.Length, null, 0, &outLen, SQL_DRIVER_NOPROMPT));
            }
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLAllocHandle(SQL_HANDLE_STMT, hDbc, &hStmt));
            Assert.True(OdbcDriver.Handles.TryGet(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmtObj) && stmtObj is not null);

            // 1. SQL_ATTR_CURSOR_TYPE: FORWARD_ONLY & STATIC succeed; KEYSET_DRIVEN & DYNAMIC refuse HYC00 without mutating.
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_CURSOR_TYPE, (void*)SQL_CURSOR_STATIC, 0));
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_CURSOR_TYPE, (void*)SQL_CURSOR_FORWARD_ONLY, 0));

            foreach (uint badCursor in new[] { SQL_CURSOR_KEYSET_DRIVEN, SQL_CURSOR_DYNAMIC })
            {
                Assert.Equal(SQL_ERROR, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_CURSOR_TYPE, (void*)badCursor, 0));
                Assert.Equal("HYC00", ReadOdbcDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal($"NotModelled.OdbcStmtAttrCursorType({badCursor})", stmtObj.LastRefusalReason);

                uint readBack = 999;
                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLGetStmtAttrW(hStmt, SQL_ATTR_CURSOR_TYPE, &readBack, 0, null));
                Assert.Equal(SQL_CURSOR_FORWARD_ONLY, readBack);
            }
            Assert.Equal(SQL_ERROR, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_CURSOR_TYPE, (void*)999, 0));
            Assert.Equal("HY024", ReadOdbcDiagSqlState(SQL_HANDLE_STMT, hStmt));

            // 2. SQL_ATTR_CURSOR_SENSITIVITY: SQL_UNSPECIFIED succeeds; SQL_INSENSITIVE & SQL_SENSITIVE refuse HYC00.
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_CURSOR_SENSITIVITY, (void*)SQL_UNSPECIFIED, 0));
            foreach (uint badSens in new[] { SQL_INSENSITIVE, SQL_SENSITIVE })
            {
                Assert.Equal(SQL_ERROR, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_CURSOR_SENSITIVITY, (void*)badSens, 0));
                Assert.Equal("HYC00", ReadOdbcDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal($"NotModelled.OdbcStmtAttrCursorSensitivity({badSens})", stmtObj.LastRefusalReason);

                uint readBack = 999;
                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLGetStmtAttrW(hStmt, SQL_ATTR_CURSOR_SENSITIVITY, &readBack, 0, null));
                Assert.Equal(SQL_UNSPECIFIED, readBack);
            }
            Assert.Equal(SQL_ERROR, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_CURSOR_SENSITIVITY, (void*)999, 0));
            Assert.Equal("HY024", ReadOdbcDiagSqlState(SQL_HANDLE_STMT, hStmt));

            // 3. SQL_ATTR_CONCURRENCY: SQL_CONCUR_READ_ONLY succeeds; LOCK / ROWVER / VALUES refuse HYC00.
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_CONCURRENCY, (void*)SQL_CONCUR_READ_ONLY, 0));
            foreach (uint badConcur in new[] { SQL_CONCUR_LOCK, SQL_CONCUR_ROWVER, SQL_CONCUR_VALUES })
            {
                Assert.Equal(SQL_ERROR, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_CONCURRENCY, (void*)badConcur, 0));
                Assert.Equal("HYC00", ReadOdbcDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal($"NotModelled.OdbcStmtAttrConcurrency({badConcur})", stmtObj.LastRefusalReason);

                uint readBack = 999;
                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLGetStmtAttrW(hStmt, SQL_ATTR_CONCURRENCY, &readBack, 0, null));
                Assert.Equal(SQL_CONCUR_READ_ONLY, readBack);
            }
            Assert.Equal(SQL_ERROR, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_CONCURRENCY, (void*)999, 0));
            Assert.Equal("HY024", ReadOdbcDiagSqlState(SQL_HANDLE_STMT, hStmt));

            // 4. SQL_ATTR_MAX_LENGTH: 0 succeeds; non-zero refuses HYC00 without mutating.
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_MAX_LENGTH, (void*)0, 0));
            Assert.Equal(SQL_ERROR, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_MAX_LENGTH, (void*)256, 0));
            Assert.Equal("HYC00", ReadOdbcDiagSqlState(SQL_HANDLE_STMT, hStmt));
            Assert.Equal("NotModelled.OdbcStmtAttrMaxLength(256)", stmtObj.LastRefusalReason);
            nuint readMaxLen = 999;
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLGetStmtAttrW(hStmt, SQL_ATTR_MAX_LENGTH, &readMaxLen, 0, null));
            Assert.Equal((nuint)0, readMaxLen);

            // 5. SQL_ATTR_NOSCAN: SQL_NOSCAN_OFF succeeds; SQL_NOSCAN_ON refuses HYC00 without mutating.
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_NOSCAN, (void*)SQL_NOSCAN_OFF, 0));
            Assert.Equal(SQL_ERROR, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_NOSCAN, (void*)SQL_NOSCAN_ON, 0));
            Assert.Equal("HYC00", ReadOdbcDiagSqlState(SQL_HANDLE_STMT, hStmt));
            Assert.Equal("NotModelled.OdbcStmtAttrNoscan", stmtObj.LastRefusalReason);
            uint readNoscan = 999;
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLGetStmtAttrW(hStmt, SQL_ATTR_NOSCAN, &readNoscan, 0, null));
            Assert.Equal(SQL_NOSCAN_OFF, readNoscan);
            Assert.Equal(SQL_ERROR, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_NOSCAN, (void*)999, 0));
            Assert.Equal("HY024", ReadOdbcDiagSqlState(SQL_HANDLE_STMT, hStmt));

            // 6. SQL_ATTR_QUERY_TIMEOUT: 0 succeeds; non-zero refuses HYC00 without mutating.
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_QUERY_TIMEOUT, (void*)0, 0));
            Assert.Equal(SQL_ERROR, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_QUERY_TIMEOUT, (void*)30, 0));
            Assert.Equal("HYC00", ReadOdbcDiagSqlState(SQL_HANDLE_STMT, hStmt));
            Assert.Equal("NotModelled.OdbcStmtAttrQueryTimeout(30)", stmtObj.LastRefusalReason);
            nuint readTimeout = 999;
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLGetStmtAttrW(hStmt, SQL_ATTR_QUERY_TIMEOUT, &readTimeout, 0, null));
            Assert.Equal((nuint)0, readTimeout);

            // 7. SQL_ATTR_USE_BOOKMARKS: SQL_UB_OFF succeeds; FIXED / VARIABLE refuse HYC00 without mutating.
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_USE_BOOKMARKS, (void*)SQL_UB_OFF, 0));
            foreach (uint badUb in new[] { SQL_UB_FIXED, SQL_UB_VARIABLE })
            {
                Assert.Equal(SQL_ERROR, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_USE_BOOKMARKS, (void*)badUb, 0));
                Assert.Equal("HYC00", ReadOdbcDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal($"NotModelled.OdbcStmtAttrUseBookmarks({badUb})", stmtObj.LastRefusalReason);
                uint readUb = 999;
                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLGetStmtAttrW(hStmt, SQL_ATTR_USE_BOOKMARKS, &readUb, 0, null));
                Assert.Equal(SQL_UB_OFF, readUb);
            }

            // 8. SQL_ATTR_FETCH_BOOKMARK_PTR: null succeeds; non-null refuses HYC00 without mutating.
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_FETCH_BOOKMARK_PTR, null, 0));
            Assert.Equal(SQL_ERROR, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_FETCH_BOOKMARK_PTR, (void*)0x1000, 0));
            Assert.Equal("HYC00", ReadOdbcDiagSqlState(SQL_HANDLE_STMT, hStmt));
            Assert.Equal("NotModelled.OdbcStmtAttrFetchBookmarkPtr", stmtObj.LastRefusalReason);
            nint readBmPtr = -1;
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLGetStmtAttrW(hStmt, SQL_ATTR_FETCH_BOOKMARK_PTR, &readBmPtr, 0, null));
            Assert.Equal(0, readBmPtr);

            // 9. SQL_ATTR_KEYSET_SIZE: 0 succeeds; non-zero refuses HYC00 without mutating.
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_KEYSET_SIZE, (void*)0, 0));
            Assert.Equal(SQL_ERROR, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_KEYSET_SIZE, (void*)16, 0));
            Assert.Equal("HYC00", ReadOdbcDiagSqlState(SQL_HANDLE_STMT, hStmt));
            Assert.Equal("NotModelled.OdbcStmtAttrKeysetSize(16)", stmtObj.LastRefusalReason);
            nuint readKeyset = 999;
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLGetStmtAttrW(hStmt, SQL_ATTR_KEYSET_SIZE, &readKeyset, 0, null));
            Assert.Equal((nuint)0, readKeyset);

            // 10. SQL_ATTR_SIMULATE_CURSOR: SQL_SC_NON_UNIQUE succeeds; TRY_UNIQUE / UNIQUE refuse HYC00 without mutating.
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_SIMULATE_CURSOR, (void*)SQL_SC_NON_UNIQUE, 0));
            foreach (uint badSim in new[] { SQL_SC_TRY_UNIQUE, SQL_SC_UNIQUE })
            {
                Assert.Equal(SQL_ERROR, OdbcApi.SQLSetStmtAttrW(hStmt, SQL_ATTR_SIMULATE_CURSOR, (void*)badSim, 0));
                Assert.Equal("HYC00", ReadOdbcDiagSqlState(SQL_HANDLE_STMT, hStmt));
                Assert.Equal($"NotModelled.OdbcStmtAttrSimulateCursor({badSim})", stmtObj.LastRefusalReason);
                uint readSim = 999;
                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLGetStmtAttrW(hStmt, SQL_ATTR_SIMULATE_CURSOR, &readSim, 0, null));
                Assert.Equal(SQL_SC_NON_UNIQUE, readSim);
            }

            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLDisconnect(hDbc));
        }
        finally
        {
            _ = OdbcApi.SQLDisconnect(hDbc);
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLFreeHandle(SQL_HANDLE_DBC, hDbc));
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLFreeHandle(SQL_HANDLE_ENV, hEnv));
        }
    }

    // -------------------------------------------------------------------------
    // 3. W-09/async-operation-semantics: deterministic progress without 35ms sleep
    // -------------------------------------------------------------------------

    [Fact]
    public void AdoAsyncFetchNonBlocking_uses_deterministic_progress_signaling_without_wall_clock_sleep()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject daoDb = CreateDaoDatabase(dbPath);
        Ok(Method(daoDb, "Execute", "CREATE TABLE Items (ID LONG CONSTRAINT PK_Items PRIMARY KEY)", 128));
        for (int i = 1; i <= 40; i++)
        {
            Ok(Method(daoDb, "Execute", $"INSERT INTO Items (ID) VALUES ({i})", 128));
        }
        Ok(Method(daoDb, "Close"));

        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 1);
        try
        {
            // (a) Standard observation sequence (State -> RecordCount -> poll State):
            //     100% deterministic State=9 & partial RecordCount even if delayed before first read, then completes cleanly.
            {
                AdoRecordsetObject rs = CreateAdoRecordset();
                Ok(Put(rs, "CursorLocation", 3));
                Ok(Method(rs, "Open", "SELECT ID FROM Items ORDER BY ID", cn, 3, 1, 65));

                // Even if the caller thread was stalled past the old 35 ms window before reading State, State stays 9!
                Thread.Sleep(50);
                Assert.Equal(9, Int32Value(Ok(Get(rs, "State"))));
                int partial = Int32Value(Ok(Get(rs, "RecordCount")));
                Assert.InRange(partial, 1, 39);

                // Reading RecordCount signaled background completion immediately (no 35 ms sleep).
                var sw = Stopwatch.StartNew();
                while (Int32Value(Ok(Get(rs, "State"))) != 1 && sw.ElapsedMilliseconds < 5_000)
                {
                    Thread.Sleep(5);
                }
                Assert.Equal(1, Int32Value(Ok(Get(rs, "State"))));
                Assert.Equal(40, Int32Value(Ok(Get(rs, "RecordCount"))));
                Ok(Method(rs, "Close"));
            }

            // (b) Open -> State -> Pause -> State (without reading RecordCount) completes deterministically on the 2nd State read.
            {
                AdoRecordsetObject rs = CreateAdoRecordset();
                Ok(Put(rs, "CursorLocation", 3));
                Ok(Method(rs, "Open", "SELECT ID FROM Items ORDER BY ID", cn, 3, 1, 65));

                Assert.Equal(9, Int32Value(Ok(Get(rs, "State"))));
                Assert.Equal(1, Int32Value(Ok(Get(rs, "State"))));
                Assert.Equal(40, Int32Value(Ok(Get(rs, "RecordCount"))));
                Ok(Method(rs, "Close"));
            }

            // (c) PauseAsyncCompletion holds State=9 across repeated reads until Release(), and Close() while paused never deadlocks.
            {
                AdoRecordsetObject rs = CreateAdoRecordset();
                Ok(Put(rs, "CursorLocation", 3));
                using (AdoAsyncTestHooks.PauseScope gate = AdoAsyncTestHooks.PauseAsyncCompletion())
                {
                    Ok(Method(rs, "Open", "SELECT ID FROM Items ORDER BY ID", cn, 3, 1, 65));
                    Assert.Equal(9, Int32Value(Ok(Get(rs, "State"))));
                    Assert.InRange(Int32Value(Ok(Get(rs, "RecordCount"))), 1, 39);
                    Assert.Equal(9, Int32Value(Ok(Get(rs, "State"))));
                    // Closing while paused must cancel the background fetch immediately without deadlocking!
                    Ok(Method(rs, "Close"));
                    gate.Release();
                }
            }

            // (d) Immediate full-row navigation (MoveLast) completes immediately without sleeping 35 ms.
            {
                AdoRecordsetObject rs = CreateAdoRecordset();
                Ok(Put(rs, "CursorLocation", 3));
                Ok(Method(rs, "Open", "SELECT ID FROM Items ORDER BY ID", cn, 3, 1, 65));
                Ok(Method(rs, "MoveLast"));
                Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
                Assert.Equal(40, Int32Value(Ok(Get(rs, "RecordCount"))));
                Assert.Equal(1, Int32Value(Ok(Get(rs, "State"))));
                Ok(Method(rs, "Close"));
            }
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }
}
