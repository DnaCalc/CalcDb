using System.Runtime.InteropServices;
using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Odbc;
using CalcDb.Com.OleDb;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Storage.Windows;
using static CalcDb.Com.Odbc.OdbcAbiConstants;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 207 Track 1 follow-up to Wave 206 Track 1 (<c>BUG-PEER-LOCK-ADMISSION</c>, <c>W-12/portable-companion-session</c>,
/// <c>H-01</c>): verifies that OLE DB (<see cref="OleDbCommandObject"/>) and ODBC (<see cref="OdbcStatementExecutor"/>)
/// SQL DML (<c>INSERT</c>/<c>UPDATE</c>/<c>DELETE</c>) and DDL (<c>ALTER TABLE</c>/<c>DROP TABLE</c>) paths enforce
/// live companion lock-file page and table locks cleanly, and that <see cref="ComDatabaseSession"/> operates over
/// any <see cref="ICompanionLockFile"/> / <see cref="INativeRangeAdapter"/> without concrete Windows adapter coupling.
/// </summary>
public sealed unsafe class Wave207PeerSqlExternalLockTests : ComManagedTestBase
{
    private static readonly OdbcFunctionTable Api = OdbcExports.GetFunctionTable();
    private const int DbDenyWrite = 1;
    private const int DbPessimistic = 2;

    [DllImport("oleaut32.dll")]
    private static extern int GetErrorInfo(uint reserved, out nint errorInfo);

    private static string? ReadOleDbErrorDescription()
    {
        if (GetErrorInfo(0, out nint info) != 0 || info == 0)
        {
            return null;
        }
        try
        {
            nint bstr = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)info)[5])(info, &bstr);
            if (hr != 0 || bstr == 0)
            {
                return null;
            }
            string desc = Marshal.PtrToStringBSTR(bstr);
            Marshal.FreeBSTR(bstr);
            return desc;
        }
        finally
        {
            ComRelease(info);
        }
    }

    private string CreateSampleDatabase(string ext, int version)
    {
        string path = TempPath(ext);
        DatabaseObject db = CreateDaoDatabase(path, version);
        Ok(Method(db, "Execute", "CREATE TABLE Items (ID LONG PRIMARY KEY, Name TEXT(40))", 128));
        Ok(Method(db, "Execute", "INSERT INTO Items VALUES (1, 'Alpha')", 128));
        Ok(Method(db, "Execute", "INSERT INTO Items VALUES (2, 'Beta')", 128));
        Ok(Method(db, "Close"));
        return path;
    }

    private static (ulong TableDefPage, ulong FirstDataPage) InspectItemsPages(string dbPath)
    {
        OpenResult opened = WindowsFile.Open(dbPath, Admission.SharedReadOnly);
        Assert.True(opened.Succeeded);
        using WindowsFile wf = opened.File!;
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        ulong extentPages = wf.GetExtent() / (ulong)d.PageSize;
        var cache = new PageCache(new FilePageSource(wf, (uint)d.PageSize, 0xFFFFFF, uint.MaxValue), wf.Incarnation, d.PageSize, 32);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, d, extentPages, out _)!;
        CatalogEntry entry = cat.LocalTables(d).Single(e => e.Name == "Items");
        ulong tdefPage = (ulong)(uint)entry.Id;

        TableDefSegmentView view = TableDefSegmentView.Open((uint)entry.Id, p =>
        {
            using PagePin? pin = cache.Pin(p).Pin;
            return pin is null ? null : pin.Bytes.ToArray();
        }, d, 8, out _)!;
        TableDefinition def = TableDefDecoder.Decode(view, (uint)entry.Id, d, out _)!;
        IReadOnlyList<uint> owned = UsageMaps.Pages(new PageSource(cache), d, def.OwnedMap, extentPages, out _)!;
        return (tdefPage, owned[0]);
    }

    private static int InitializeOleDb(string dbPath, out nint dataSourceOut)
    {
        nint rawDso = 0;
        Assert.Equal(HResults.S_OK, OleDbDataSourceObject.CreateOwn(Host.HostAnchor.Standalone, 0, OleDbIids.IDBInitialize, &rawDso));
        dataSourceOut = rawDso;
        OleDbDataSourceObject dso = ComObject.Recover<OleDbDataSourceObject>(rawDso);
        nint props = dso.Head(1);

        DbProp[] propArr =
        [
            new()
            {
                PropertyId = OleDbPropIds.InitDataSource,
                Options = OleDbConstants.DBPROPOPTIONS_REQUIRED,
                Value = OleDbVariantHelper.FromBstr(dbPath),
            },
            new()
            {
                PropertyId = OleDbPropIds.InitMode,
                Options = OleDbConstants.DBPROPOPTIONS_REQUIRED,
                Value = OleDbVariantHelper.FromI4(OleDbConstants.DB_MODE_READWRITE),
            },
        ];
        try
        {
            fixed (DbProp* pProps = propArr)
            {
                var set = new DbPropSet { Properties = pProps, PropertyCount = (uint)propArr.Length, PropertySetGuid = OleDbPropSetGuids.DbInit };
                int hr = ((delegate* unmanaged[Stdcall]<nint, uint, DbPropSet*, int>)(*(nint**)props)[5])(props, 1, &set);
                if (hr != HResults.S_OK) return hr;
            }
        }
        finally
        {
            fixed (DbProp* pProps = propArr)
            {
                for (int i = 0; i < propArr.Length; i++)
                {
                    OleDbTaskMem.ClearVariant(&pProps[i].Value);
                }
            }
        }
        return ((delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)dataSourceOut)[3])(dataSourceOut);
    }

    private static int ExecuteOleDbSql(nint dsoPtr, string sql, out long rowsAffected, LockWaitPolicy? waitPolicy = null)
    {
        rowsAffected = 0;
        OleDbDataSourceObject dso = ComObject.Recover<OleDbDataSourceObject>(dsoPtr);
        nint createSess = dso.Head(2); // IDBCreateSession
        Guid iidCreateCmd = OleDbIids.IDBCreateCommand;
        nint sessPtr = 0;
        int hr = ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)createSess)[3])(createSess, 0, &iidCreateCmd, &sessPtr);
        Assert.Equal(HResults.S_OK, hr);
        try
        {
            if (waitPolicy is { } wp)
            {
                ComObject.Recover<OleDbSessionObject>(sessPtr).Transactions.WaitPolicy = wp;
            }
            return ExecuteOleDbSqlOnSession(sessPtr, sql, out rowsAffected);
        }
        finally
        {
            ComRelease(sessPtr);
        }
    }

    private static int ExecuteOleDbSqlOnSession(nint sessPtr, string sql, out long rowsAffected)
    {
        rowsAffected = 0;
        if (GetErrorInfo(0, out nint stale) == 0 && stale != 0)
        {
            ComRelease(stale);
        }
        Guid iidCmdText = OleDbIids.ICommandText;
        nint cmdPtr = 0;
        int hr = ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)sessPtr)[3])(sessPtr, 0, &iidCmdText, &cmdPtr);
        Assert.Equal(HResults.S_OK, hr);
        try
        {
            Guid dialect = OleDbDialectGuids.Default;
            fixed (char* pSql = sql)
            {
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, char*, int>)(*(nint**)cmdPtr)[7])(cmdPtr, &dialect, pSql));
            }
            Guid iidNull = Guid.Empty;
            long ra = 0;
            nint rs = 0;
            hr = ((delegate* unmanaged<nint, nint, Guid*, DbParams*, long*, nint*, int>)(*(nint**)cmdPtr)[4])(cmdPtr, 0, &iidNull, null, &ra, &rs);
            rowsAffected = ra;
            return hr;
        }
        finally
        {
            ComRelease(cmdPtr);
        }
    }

    private static void ComRelease(nint punk)
    {
        if (punk == 0) return;
        _ = ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)punk)[2])(punk);
    }

    private static (nint hEnv, nint hDbc, nint hStmt) OpenOdbc(string dbPath)
    {
        nint hEnv = 0;
        nint hDbc = 0;
        nint hStmt = 0;
        Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_ENV, 0, &hEnv));
        Assert.Equal(SQL_SUCCESS, Api.SQLSetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, (void*)SQL_OV_ODBC3_80, 0));
        Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DBC, hEnv, &hDbc));
        string connStr = $"Driver={{CalcDb ODBC Driver}};DBQ={{{dbPath}}};";
        fixed (char* pIn = connStr)
        {
            ushort* pOut = stackalloc ushort[512];
            short outLen = 0;
            Assert.Equal(SQL_SUCCESS, Api.SQLDriverConnectW(hDbc, 0, (ushort*)pIn, (short)connStr.Length, pOut, 512, &outLen, SQL_DRIVER_NOPROMPT));
        }
        Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc, &hStmt));
        return (hEnv, hDbc, hStmt);
    }

    private static void CloseOdbc(nint hEnv, nint hDbc, nint hStmt)
    {
        if (hStmt != 0) Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_STMT, hStmt));
        if (hDbc != 0)
        {
            Api.SQLDisconnect(hDbc);
            Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc));
        }
        if (hEnv != 0) Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_ENV, hEnv));
    }

    private static short ExecOdbc(nint hStmt, string sql)
    {
        fixed (char* p = sql)
        {
            return Api.SQLExecDirectW(hStmt, (ushort*)p, sql.Length);
        }
    }

    private static (string SqlState, int NativeError, string Message) ReadOdbcDiag(nint hStmt)
    {
        ushort* state = stackalloc ushort[6];
        ushort* msg = stackalloc ushort[512];
        int nativeErr = 0;
        short msgLen = 0;
        short rc = Api.SQLGetDiagRecW(SQL_HANDLE_STMT, hStmt, 1, state, &nativeErr, msg, 512, &msgLen);
        Assert.True(rc is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO, $"Expected ODBC diagnostic record, got rc={rc}.");
        return (new string((char*)state, 0, 5), nativeErr, new string((char*)msg, 0, Math.Min((int)msgLen, 511)));
    }

    // -------------------------------------------------------------------------
    // 1. DAO holds table/page lock -> OLE DB & ODBC DML/DDL refuse cleanly,
    //    then succeed once DAO releases
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void Dao_HeldTableAndPageLocks_BlockOleDbAndOdbc_SqlDmlAndDdl_UntilReleased(string ext, int version)
    {
        string path = CreateSampleDatabase(ext, version);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject daoDb = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path)));

        // DAO opens a pessimistic dynaset with dbDenyWrite and begins an Edit (holds table-open, dbDenyWrite, AND page-write OS locks!).
        RecordsetObject rs = Recover<RecordsetObject>(Ok(Method(daoDb, "OpenRecordset", "Items", DbOpenDynaset, DbDenyWrite, DbPessimistic)));
        Ok(Method(rs, "Edit"));

        // 1a. OLE DB UPDATE, INSERT, and DROP TABLE must fail cleanly due to DAO's external companion locks
        // (verified via IErrorInfo description so we prove ExternalSqlLockGuard fired, NOT PoolCoordinatedPublicationTarget; Gate 4 Finding #7).
        Assert.Equal(HResults.S_OK, InitializeOleDb(path, out nint oleDso));
        try
        {
            int updHr = ExecuteOleDbSql(oleDso, "UPDATE Items SET Name = 'OleDbBlocked' WHERE ID = 1", out long updRows);
            Assert.Equal(OleDbHResults.DB_E_ERRORSOCCURRED, updHr);
            Assert.Equal(0, updRows);
            string? updDesc = ReadOleDbErrorDescription();
            Assert.NotNull(updDesc);
            Assert.Contains("lock", updDesc!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("not coordinated", updDesc!, StringComparison.OrdinalIgnoreCase);

            int insHr = ExecuteOleDbSql(oleDso, "INSERT INTO Items VALUES (3, 'OleDbIns')", out long insRows);
            Assert.Equal(OleDbHResults.DB_E_ERRORSOCCURRED, insHr);
            Assert.Equal(0, insRows);
            string? insDesc = ReadOleDbErrorDescription();
            Assert.NotNull(insDesc);
            Assert.Contains("lock", insDesc!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("not coordinated", insDesc!, StringComparison.OrdinalIgnoreCase);

            int dropHr = ExecuteOleDbSql(oleDso, "DROP TABLE Items", out _);
            Assert.Equal(OleDbHResults.E_FAIL, dropHr);
            string? dropDesc = ReadOleDbErrorDescription();
            Assert.NotNull(dropDesc);
            Assert.Contains("lock", dropDesc!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("not coordinated", dropDesc!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            ComRelease(oleDso);
        }

        // 1b. ODBC UPDATE, INSERT, and DROP TABLE must fail cleanly with SQLState 40001 and ACE lock error (3262/3260/3211).
        (nint hEnv, nint hDbc, nint hStmt) = OpenOdbc(path);
        try
        {
            Assert.Equal(SQL_ERROR, ExecOdbc(hStmt, "UPDATE Items SET Name = 'OdbcBlocked' WHERE ID = 1"));
            (string updState, int updErr, string updMsg) = ReadOdbcDiag(hStmt);
            Assert.Equal("40001", updState);
            Assert.True(updErr is 3260 or 3261 or 3262, $"Expected lock error 3260/3261/3262, got {updErr}: {updMsg}");
            Assert.DoesNotContain("not coordinated", updMsg, StringComparison.OrdinalIgnoreCase);

            Assert.Equal(SQL_ERROR, ExecOdbc(hStmt, "INSERT INTO Items VALUES (3, 'OdbcIns')"));
            (string insState, int insErr, string insMsg) = ReadOdbcDiag(hStmt);
            Assert.Equal("40001", insState);
            Assert.True(insErr is 3260 or 3261 or 3262, $"Expected lock error 3260/3261/3262, got {insErr}: {insMsg}");

            Assert.Equal(SQL_ERROR, ExecOdbc(hStmt, "DROP TABLE Items"));
            (string dropState, int dropErr, string dropMsg) = ReadOdbcDiag(hStmt);
            Assert.Equal("40001", dropState);
            Assert.True(dropErr is 3211 or 3262, $"Expected DDL lock error 3211/3262, got {dropErr}: {dropMsg}");
        }
        finally
        {
            CloseOdbc(hEnv, hDbc, hStmt);
        }

        // Release DAO's edit/table locks and close DAO.
        Ok(Method(rs, "CancelUpdate"));
        Ok(Method(rs, "Close"));
        Ok(Method(daoDb, "Close"));

        // Now OLE DB UPDATE and ODBC ALTER TABLE + UPDATE + DROP TABLE all succeed cleanly!
        Assert.Equal(HResults.S_OK, InitializeOleDb(path, out nint oleDso2));
        try
        {
            int updHr = ExecuteOleDbSql(oleDso2, "UPDATE Items SET Name = 'OleDbOk' WHERE ID = 1", out long updRows);
            Assert.Equal(HResults.S_OK, updHr);
            Assert.Equal(1, updRows);
        }
        finally
        {
            ComRelease(oleDso2);
        }

        (nint hEnv2, nint hDbc2, nint hStmt2) = OpenOdbc(path);
        try
        {
            Assert.Equal(SQL_SUCCESS, ExecOdbc(hStmt2, "UPDATE Items SET Name = 'OdbcOk' WHERE ID = 2"));
            Assert.Equal(SQL_SUCCESS, ExecOdbc(hStmt2, "ALTER TABLE Items ADD COLUMN Details TEXT(20)"));
            Assert.Equal(SQL_SUCCESS, ExecOdbc(hStmt2, "DROP TABLE Items"));
        }
        finally
        {
            CloseOdbc(hEnv2, hDbc2, hStmt2);
        }
    }

    // -------------------------------------------------------------------------
    // 2. Peer companion lock holder stays open the whole time:
    //    OLE DB & ODBC fail while peer holds OS page/table lock, and succeed
    //    immediately on release while peer remains connected
    // -------------------------------------------------------------------------

    [Fact]
    public void PeerCompanionLocks_BlockAndUnblock_OleDbAndOdbc_WhilePeerRemainsConnected()
    {
        string path = CreateSampleDatabase(".accdb", DbVersion120);
        (ulong tdefPage, ulong dataPage) = InspectItemsPages(path);

        using LockFile peerLock = LockFile.Join(path, "PEER-BOX", "peeruser", out int? joinErr)!;
        Assert.Null(joinErr);
        using var peerAdapter = (WindowsNativeRangeAdapter)peerLock.CreateRangeAdapter("peer", disposeLockFileWithAdapter: false);

        // Set short wait policy via opening OLE DB & ODBC connections directly.
        Assert.Equal(HResults.S_OK, InitializeOleDb(path, out nint oleDso));
        (nint hEnv, nint hDbc, nint hStmt) = OpenOdbc(path);
        try
        {
            // Shorten wait policy on ODBC connection so test runs fast without 2s timeout sleeps.
            Assert.True(OdbcHandleTable.Default.TryGet(SQL_HANDLE_DBC, hDbc, out OdbcHandle? rawDbc));
            OdbcConnectionHandle dbcHandle = (OdbcConnectionHandle)rawDbc!;
            dbcHandle.Database!.Transactions.WaitPolicy = LockWaitPolicy.NoWait;

            // 2a. Peer holds OS page lock on Items' data page -> BOTH ODBC and OLE DB UPDATE refuse with peeruser/PEER-BOX,
            // then BOTH succeed as soon as peer unlocks while peer remains connected (Gate 4 Finding #7)!
            NativeRangeAcquireResult pageGrant = peerAdapter.Acquire(new NativeRangeRequest
            {
                RequestId = 1,
                Generation = 1,
                LogicalOwnerId = new LockerId(901),
                FileSessionIncarnation = peerLock.BackingFile.Incarnation,
                TargetHandleOwner = "peer",
                ResourceNamespace = NativeResourceNamespace.LockFile,
                Offset = CompanionLockOffsets.PageLockOffset(dataPage),
                Length = CompanionLockOffsets.PageLockLength,
                SharedOrExclusive = NativeLockMode.Exclusive,
                WaitIntent = NativeWaitIntent.Immediate,
            });
            Assert.True(pageGrant.Granted);
            try
            {
                Assert.Equal(SQL_ERROR, ExecOdbc(hStmt, "UPDATE Items SET Name = 'BlockedByPage' WHERE ID = 1"));
                (string st, int err, string msg) = ReadOdbcDiag(hStmt);
                Assert.Equal("40001", st);
                Assert.Equal(3260, err);
                Assert.Contains("peeruser", msg, StringComparison.Ordinal);
                Assert.Contains("PEER-BOX", msg, StringComparison.Ordinal);

                int oleUpdHr = ExecuteOleDbSql(oleDso, "UPDATE Items SET Name = 'BlockedOleDb' WHERE ID = 1", out long oleUpdRows, LockWaitPolicy.NoWait);
                Assert.Equal(OleDbHResults.DB_E_ERRORSOCCURRED, oleUpdHr);
                Assert.Equal(0, oleUpdRows);
                string? oleUpdDesc = ReadOleDbErrorDescription();
                Assert.NotNull(oleUpdDesc);
                Assert.Contains("peeruser", oleUpdDesc!, StringComparison.Ordinal);
                Assert.Contains("PEER-BOX", oleUpdDesc!, StringComparison.Ordinal);
            }
            finally
            {
                Assert.True(peerAdapter.Release(pageGrant.Grant!).Succeeded);
            }

            // Peer is STILL connected on .laccdb slot 1, and BOTH ODBC and OLE DB UPDATE now succeed immediately!
            Assert.Equal(SQL_SUCCESS, ExecOdbc(hStmt, "UPDATE Items SET Name = 'UnblockedOdbc' WHERE ID = 1"));
            Assert.Equal(HResults.S_OK, ExecuteOleDbSql(oleDso, "UPDATE Items SET Name = 'UnblockedOleDb' WHERE ID = 2", out long okRows, LockWaitPolicy.NoWait));
            Assert.Equal(1, okRows);

            // 2b. Peer holds per-slot table-open read lock -> BOTH ODBC and OLE DB DROP TABLE refuse 3262 with peeruser/PEER-BOX,
            // then OLE DB DROP TABLE succeeds on release!
            NativeRangeAcquireResult tblOpenGrant = peerAdapter.Acquire(new NativeRangeRequest
            {
                RequestId = 2,
                Generation = 1,
                LogicalOwnerId = new LockerId(901),
                FileSessionIncarnation = peerLock.BackingFile.Incarnation,
                TargetHandleOwner = "peer",
                ResourceNamespace = NativeResourceNamespace.LockFile,
                Offset = CompanionLockOffsets.TableReadLockOffset(tdefPage, peerLock.Slot),
                Length = 1,
                SharedOrExclusive = NativeLockMode.Exclusive,
                WaitIntent = NativeWaitIntent.Immediate,
            });
            Assert.True(tblOpenGrant.Granted);
            try
            {
                Assert.Equal(SQL_ERROR, ExecOdbc(hStmt, "DROP TABLE Items"));
                (string st, int err, string msg) = ReadOdbcDiag(hStmt);
                Assert.Equal("40001", st);
                Assert.Equal(3262, err);
                Assert.Contains("peeruser", msg, StringComparison.Ordinal);

                int oleDropHr = ExecuteOleDbSql(oleDso, "DROP TABLE Items", out _, LockWaitPolicy.NoWait);
                Assert.Equal(OleDbHResults.E_FAIL, oleDropHr);
                string? oleDropDesc = ReadOleDbErrorDescription();
                Assert.NotNull(oleDropDesc);
                Assert.Contains("peeruser", oleDropDesc!, StringComparison.Ordinal);
            }
            finally
            {
                Assert.True(peerAdapter.Release(tblOpenGrant.Grant!).Succeeded);
            }

            // Peer is STILL connected on .laccdb slot 1; OLE DB DROP TABLE now succeeds!
            Assert.Equal(HResults.S_OK, ExecuteOleDbSql(oleDso, "DROP TABLE Items", out _, LockWaitPolicy.NoWait));
        }
        finally
        {
            CloseOdbc(hEnv, hDbc, hStmt);
            ComRelease(oleDso);
        }
    }

    // -------------------------------------------------------------------------
    // 2c. Gate 4 Finding #1: Manual transactions retain external companion locks
    //     until Commit/Rollback (SQLEndTran / ITransactionLocal)
    // -------------------------------------------------------------------------

    [Fact]
    public void ManualTransaction_RetainsExternalPageLocks_UntilCommitOrRollback_InOdbcAndOleDb()
    {
        string path = CreateSampleDatabase(".accdb", DbVersion120);
        (_, ulong dataPage) = InspectItemsPages(path);

        using LockFile peerLock = LockFile.Join(path, "PEER-TXN", "txnpeer", out int? joinErr)!;
        Assert.Null(joinErr);
        using var peerAdapter = (WindowsNativeRangeAdapter)peerLock.CreateRangeAdapter("peer", disposeLockFileWithAdapter: false);

        NativeRangeRequest PeerPageReq(ulong reqId) => new()
        {
            RequestId = reqId,
            Generation = 1,
            LogicalOwnerId = new LockerId(950),
            FileSessionIncarnation = peerLock.BackingFile.Incarnation,
            TargetHandleOwner = "peer",
            ResourceNamespace = NativeResourceNamespace.LockFile,
            Offset = CompanionLockOffsets.PageLockOffset(dataPage),
            Length = CompanionLockOffsets.PageLockLength,
            SharedOrExclusive = NativeLockMode.Exclusive,
            WaitIntent = NativeWaitIntent.Immediate,
        };

        // ODBC manual transaction (SQL_AUTOCOMMIT_OFF): UPDATE holds external page lock until SQLEndTran(SQL_COMMIT).
        (nint hEnv, nint hDbc, nint hStmt) = OpenOdbc(path);
        try
        {
            Assert.Equal(SQL_SUCCESS, Api.SQLSetConnectAttrW(hDbc, SQL_ATTR_AUTOCOMMIT, (void*)SQL_AUTOCOMMIT_OFF, 0));
            Assert.Equal(SQL_SUCCESS, ExecOdbc(hStmt, "UPDATE Items SET Name = 'OdbcTxn' WHERE ID = 1"));

            // While transaction is still uncommitted, peer MUST be denied the page lock!
            NativeRangeAcquireResult blocked = peerAdapter.Acquire(PeerPageReq(1));
            Assert.False(blocked.Granted);

            // Commit releases the retained external page lock cleanly!
            Assert.Equal(SQL_SUCCESS, Api.SQLEndTran(SQL_HANDLE_DBC, hDbc, SQL_COMMIT));
            NativeRangeAcquireResult unblocked = peerAdapter.Acquire(PeerPageReq(2));
            Assert.True(unblocked.Granted);
            Assert.True(peerAdapter.Release(unblocked.Grant!).Succeeded);
        }
        finally
        {
            CloseOdbc(hEnv, hDbc, hStmt);
        }

        // OLE DB manual transaction (ITransactionLocal): UPDATE holds external page lock until Abort/Commit.
        Assert.Equal(HResults.S_OK, InitializeOleDb(path, out nint oleDso));
        try
        {
            OleDbDataSourceObject dso = ComObject.Recover<OleDbDataSourceObject>(oleDso);
            nint createSess = dso.Head(2);
            Guid iidCreateCmd = OleDbIids.IDBCreateCommand;
            nint sessPtr = 0;
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)createSess)[3])(createSess, 0, &iidCreateCmd, &sessPtr));
            try
            {
                OleDbSessionObject sessObj = ComObject.Recover<OleDbSessionObject>(sessPtr);
                nint txLocal = sessObj.Head(4); // ITransactionLocal
                uint txLevel = 0;
                // ITransactionLocal::StartTransaction (vtable slot 6: 0=QI,1=AddRef,2=Release,3=Commit,4=Abort,5=GetTransactionInfo,6=GetOptionsObject,7=StartTransaction)
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int, uint, nint, uint*, int>)(*(nint**)txLocal)[7])(txLocal, OleDbConstants.ISOLATIONLEVEL_READCOMMITTED, 0, 0, &txLevel));
                Assert.Equal(1u, txLevel);

                Assert.Equal(HResults.S_OK, ExecuteOleDbSqlOnSession(sessPtr, "UPDATE Items SET Name = 'OleDbTxn' WHERE ID = 2", out long ra));
                Assert.Equal(1, ra);

                // While OLE DB transaction is active, peer MUST be denied the page lock!
                NativeRangeAcquireResult blocked = peerAdapter.Acquire(PeerPageReq(3));
                Assert.False(blocked.Granted);

                // ITransaction::Abort (vtable slot 4) releases the retained external page lock cleanly!
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint, int, int, int>)(*(nint**)txLocal)[4])(txLocal, 0, 0, 0));
                NativeRangeAcquireResult unblocked = peerAdapter.Acquire(PeerPageReq(4));
                Assert.True(unblocked.Granted);
                Assert.True(peerAdapter.Release(unblocked.Grant!).Succeeded);
            }
            finally
            {
                ComRelease(sessPtr);
            }
        }
        finally
        {
            ComRelease(oleDso);
        }
    }

    // -------------------------------------------------------------------------
    // 3. H-01 decoupling: ComDatabaseSession works with any ICompanionLockFile
    //    (zero concrete LockFile or WindowsNativeRangeAdapter dependency)
    // -------------------------------------------------------------------------

    private sealed class SyntheticCompanionLockFile(
        IPositionedFile backingFile,
        PortableNativeRangeAdapter adapter,
        int slot,
        string peerUser,
        string peerMachine) : ICompanionLockFile
    {
        public string Path => "synthetic.laccdb";
        public int Slot => slot;
        public IPositionedFile BackingFile => backingFile;
        public bool Disposed { get; private set; }

        public INativeRangeAdapter CreateRangeAdapter(string targetHandleOwner = "session", bool disposeLockFileWithAdapter = false) =>
            adapter;

        public bool TryReadSlotRecord(int s, out string? user, out string? machine)
        {
            user = peerUser;
            machine = peerMachine;
            return s >= 1 && s <= CompanionLockOffsets.MaxSlots;
        }

        public bool TryReadOtherActiveHolder(out string? user, out string? machine)
        {
            user = peerUser;
            machine = peerMachine;
            return true;
        }

        public bool TryFindTableLockHolder(ulong tableDefPage, out string? user, out string? machine)
        {
            user = peerUser;
            machine = peerMachine;
            return true;
        }

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void ComDatabaseSession_OperatesOverPortableICompanionLockFile_WithoutWindowsAdapterCoupling()
    {
        string path = CreateSampleDatabase(".accdb", DbVersion120);
        SessionFile? sf = SessionFile.Open(path, Admission.SharedReadWrite, out _);
        Assert.NotNull(sf);

        FormatDescriptor d = FormatDescriptor.Jet4Family;
        byte[] page0 = new byte[d.PageSize];
        Assert.Equal(TransferStatus.Complete, sf!.ReadAt(0, page0).Status);
        Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(page0, out FileProfile? profile, d));
        DatabaseHeader header = DatabaseHeader.Decode(page0, d);
        ulong pageCount = sf.GetExtent() / (ulong)d.PageSize;
        var cache = new PageCache(new FilePageSource(sf, (uint)d.PageSize, 0xFFFFFF, uint.MaxValue), sf.Incarnation, d.PageSize, 32);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, d, pageCount, out _)!;

        var sharedAdapter = new PortableNativeRangeAdapter();
        var syntheticLock = new SyntheticCompanionLockFile(sf, sharedAdapter, slot: 2, peerUser: "linuxpeer", peerMachine: "LINUX-NODE");

        var session = new ComDatabaseSession(
            sf,
            syntheticLock,
            cache,
            profile!,
            header,
            pageCount,
            catalog,
            readOnly: false,
            ownerLabel: "H01-Test",
            exclusive: false);

        try
        {
            Assert.True(session.HasExternalLockFile);

            // Simulate a peer holding page 9 lock in the shared PortableNativeRangeAdapter.
            NativeRangeAcquireResult peerPage = sharedAdapter.Acquire(new NativeRangeRequest
            {
                RequestId = 100,
                Generation = 1,
                LogicalOwnerId = new LockerId(999),
                FileSessionIncarnation = sf.Incarnation,
                TargetHandleOwner = "session",
                ResourceNamespace = NativeResourceNamespace.LockFile,
                Offset = CompanionLockOffsets.PageLockOffset(9),
                Length = CompanionLockOffsets.PageLockLength,
                SharedOrExclusive = NativeLockMode.Exclusive,
            });
            Assert.True(peerPage.Granted);

            Assert.False(session.TryAcquireExternalPageLock(9, LockWaitPolicy.NoWait, out string user, out string host, out ExternalPageLockConflict conflict));
            Assert.Equal(ExternalPageLockConflict.PageLocked, conflict);
            Assert.Equal("linuxpeer", user);
            Assert.Equal("LINUX-NODE", host);

            Assert.True(sharedAdapter.Release(peerPage.Grant!).Succeeded);
            Assert.True(session.TryAcquireExternalPageLock(9, LockWaitPolicy.NoWait, out _, out _, out _));

            // Gate 4 Finding #3: leave both database-lock-mode sentinel AND held page lock active at DisposeAll(),
            // and verify ComDatabaseSession.DisposeLockFile() releases every grant on non-IDisposable PortableNativeRangeAdapter.
            session.ConfigureDatabaseLockMode(preferRowLevel: false);
            Assert.NotEmpty(sharedAdapter.ActiveGrants);
        }
        finally
        {
            session.DisposeAll();
        }

        Assert.True(syntheticLock.Disposed);
        Assert.Empty(sharedAdapter.ActiveGrants);
    }
}
