using System.Runtime.InteropServices;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoObject = CalcDb.Com.Ado.AdoObject;
using AdoxCatalogObject = CalcDb.Com.Ado.AdoxCatalogObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Storage.Windows;

namespace CalcDb.Com.Tests;

/// <summary>
/// End-to-end managed COM replay tests for Wave 176 Track 2:
/// <list type="bullet">
/// <item>ADO <c>Connection.CommitTrans</c> preserving <c>Connection.Errors</c> (<c>R-TXN-1</c>, <c>W-09</c>;
/// <c>evidence/r-txn-1/local-dao-ado-two-rows</c> <c>5b1c91d28f.a1</c> calls 18–32).</item>
/// <item><c>ADOX</c> companion TypeLib <c>TLIBATTR.wLibFlags = 8</c> (<c>LIBFLAG_FHASDISKIMAGE</c>; <c>R-ACT-1</c>, <c>W-08</c>;
/// <c>evidence/r-oledb-odbc/act-describe-companion-libraries</c> <c>e074bad337.a1</c> call 3).</item>
/// <item>Cross-process <c>.laccdb</c> OS page-lock detection, retry, <c>3218</c> failure tuple, and transaction-scoped
/// external lock holding on ADO <c>Connection.Execute</c> and <c>Command.Execute</c> (<c>R-LOCK-1</c>, <c>R-ADO-1</c>, <c>W-09</c>;
/// <c>evidence/r-q2-ado-misc/results-timeout-lock-wait</c> <c>2e260b57a7.a1</c> calls 14–58,
/// <c>evidence/r-oledb-odbc/txn-two-process</c> <c>5e012e129f.a1</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave176ComAdoCommitErrorsAdoxFlagsAndLockTests : ComManagedTestBase
{
    private const string Rtxn1AccdbSha = "f7231a9c03dc37d275873d9e37b12b27b272064cb4e81c5bd82f05b3d64faa0b";
    private const string Rq2AdoMiscMainSha = "dfe5bf3ce6e08aeb6e9f3b4edb71b33feda26e2cd4b1380709b9bfb6ef642c5b";
    private const string RoledbOdbcAccdbSha = "db670a316a8bb69b6827d8670b76c3881f47a3b61d8399c2a320fddcf3301e40";

    // =========================================================================
    // 1. r-txn-1/local-dao-ado-two-rows: CommitTrans preserves Connection.Errors
    // =========================================================================

    [Fact]
    public void R_txn_1_local_dao_ado_two_rows_CommitTrans_preserves_Connection_Errors()
    {
        // Verbatim replay of evidence/r-txn-1/local-dao-ado-two-rows (5b1c91d28f.a1 calls 18-32).
        string path = CopyFixture(Rtxn1AccdbSha, ".accdb");

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        DispatchObject wss = Recover<DispatchObject>(Ok(Get(eng, "Workspaces")));
        DispatchObject ws = Item(wss, 0);

        AdoConnectionObject cn = OpenAceConnection(path);

        // Calls 18-19: DAO BeginTrans + UPDATE row ID = 1.
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(db, "Execute", "UPDATE T SET V = 9 WHERE ID = 1", 128));

        // Call 20: ADO BeginTrans -> 1.
        Assert.Equal(1, Int32Value(Ok(Method(cn, "BeginTrans"))));

        // Call 21: ADO UPDATE row ID = 5 (same page as ID = 1) fails 0x80004005 (3260 vs in-process DAO).
        Failure execFail = Fail(Method(cn, "Execute", "UPDATE T SET V = 101 WHERE ID = 5", Missing(), 129));
        string expectedDesc = $"Could not update; currently locked by user 'admin' on machine '{Environment.MachineName}'.";
        Assert.Equal(unchecked((int)0x80004005), execFail.Scode);
        Assert.Equal(AceErrorSource, execFail.Source);
        Assert.Equal(expectedDesc, execFail.Description);
        Assert.Equal(5003218, execFail.HelpContext);
        Assert.Equal(AdoObject.IidCommand, execFail.ErrorInfoIid);

        // Calls 22-24: cn.Errors.Count == 1 with SQLState "3260" and NativeError -533791822.
        AssertConnectionSingleError(cn, unchecked((int)0x80004005), expectedDesc, AceErrorSource, "3260", -533791822);

        // Calls 25-26: cn.CommitTrans() + ws.Rollback().
        Ok(Method(cn, "CommitTrans"));
        Ok(Method(ws, "Rollback"));

        // Calls 27-29: eng.Errors.Count == 0 (VT_I2).
        DispatchObject engErrors = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
        Assert.Equal((short)0, Int16Value(Ok(Get(engErrors, "Count"))));

        // Calls 30-32: cn.Errors.Count is STILL 1 (preserved across successful CommitTrans)!
        AssertConnectionSingleError(cn, unchecked((int)0x80004005), expectedDesc, AceErrorSource, "3260", -533791822);

        // Regression check: a subsequent successful Execute clears Connection.Errors back to 0.
        Ok(Method(cn, "Execute", "UPDATE T SET V = 101 WHERE ID = 5", Missing(), 129));
        DispatchObject cnErrorsAfter = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Assert.Equal(0, Int32Value(Ok(Get(cnErrorsAfter, "Count"))));
    }

    // =========================================================================
    // 2. r-oledb-odbc/act-describe-companion-libraries: ADOX wLibFlags == 8
    // =========================================================================

    [Fact]
    public void R_oledb_odbc_act_describe_companion_libraries_Adox_TypeLib_reports_LIBFLAG_FHASDISKIMAGE_8()
    {
        // Verbatim replay of evidence/r-oledb-odbc/act-describe-companion-libraries (e074bad337.a1 calls 1-4).
        ComLibraries.EnsureRegistered();
        string? failureStepBefore = TypeLibrary.BuildFailureStep;

        nint catalogPtr = 0;
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &catalogPtr));
        try
        {
            uint tiCount = 0;
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint*, int>)(*(nint**)catalogPtr)[3])(catalogPtr, &tiCount));
            Assert.Equal(1u, tiCount);

            nint ti = 0;
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, uint, nint*, int>)(*(nint**)catalogPtr)[4])(catalogPtr, 0, 0, &ti));
            Assert.NotEqual(0, ti);
            try
            {
                nint lib = 0;
                uint typeIndex = 0;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint*, uint*, int>)(*(nint**)ti)[18])(ti, &lib, &typeIndex)); // ITypeInfo::GetContainingTypeLib
                Assert.NotEqual(0, lib);
                try
                {
                    nint attr = 0;
                    Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint*, int>)(*(nint**)lib)[7])(lib, &attr)); // ITypeLib::GetLibAttr
                    try
                    {
                        // TLIBATTR layout on x64: guid (0..15), lcid (16..19), syskind (20..23), wMajorVerNum (24..25), wMinorVerNum (26..27), wLibFlags (28..29).
                        Assert.Equal(AdoxTypes.Library.Guid, *(Guid*)attr);
                        Assert.Equal(0, *(int*)(attr + 16));          // lcid
                        Assert.Equal(3, *(int*)(attr + 20));          // SYS_WIN64
                        Assert.Equal((ushort)6, *(ushort*)(attr + 24)); // major
                        Assert.Equal((ushort)0, *(ushort*)(attr + 26)); // minor
                        Assert.Equal((ushort)8, *(ushort*)(attr + 28)); // LIBFLAG_FHASDISKIMAGE = 8
                    }
                    finally
                    {
                        ((delegate* unmanaged<nint, nint, void>)(*(nint**)lib)[12])(lib, attr); // ReleaseTLibAttr
                    }

                    nint nameBstr = 0;
                    nint docBstr = 0;
                    Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int, nint*, nint*, uint*, nint*, int>)(*(nint**)lib)[9])(lib, -1, &nameBstr, &docBstr, null, null));
                    try
                    {
                        Assert.Equal("ADOX", Marshal.PtrToStringBSTR(nameBstr));
                        Assert.Equal("Microsoft ADO Ext. 6.0 for DDL and Security", Marshal.PtrToStringBSTR(docBstr));
                    }
                    finally
                    {
                        Marshal.FreeBSTR(nameBstr);
                        Marshal.FreeBSTR(docBstr);
                    }
                }
                finally
                {
                    ((delegate* unmanaged<nint, uint>)(*(nint**)lib)[2])(lib);
                }
            }
            finally
            {
                ((delegate* unmanaged<nint, uint>)(*(nint**)ti)[2])(ti);
            }
        }
        finally
        {
            ((delegate* unmanaged<nint, uint>)(*(nint**)catalogPtr)[2])(catalogPtr);
        }

        // Primary libraries and BuildFailureStep remain completely unaffected.
        Assert.Equal(failureStepBefore, TypeLibrary.BuildFailureStep);
        AssertPrimaryTypeLibFlags(DaoTypes.DBEngine, expectedSysKind: 1, expectedFlags: 8);
        AssertPrimaryTypeLibFlags(AdoTypes.Connection, expectedSysKind: 3, expectedFlags: 8);
    }

    // =========================================================================
    // 3. r-q2-ado-misc/results-timeout-lock-wait & r-oledb-odbc/txn-two-process
    // =========================================================================

    [Fact]
    public void R_q2_ado_misc_results_timeout_lock_wait_cross_process_laccdb_page_lock_fails_3218_on_Connection_and_Command()
    {
        // Replay of evidence/r-q2-ado-misc/results-timeout-lock-wait (2e260b57a7.a1 calls 14-58):
        // External process holds OS .laccdb lock on table K row ID = 1's data page; ADO Connection.Execute
        // and Command.Execute wait ~2s regardless of CommandTimeout (1, 2, 0) and fail 0x80004005 (3218).
        string path = CopyFixture(Rq2AdoMiscMainSha, ".accdb");

        AdoConnectionObject cn = OpenAceConnection(path);
        ulong kPage = FindTableRowPage(cn, "K");
        Assert.NotEqual(0UL, kPage);

        // Hold an external OS .laccdb byte-range lock on K's page using an independent handle (simulating Process B).
        using LockFile externalLockFile = LockFile.Join(path, Environment.MachineName, "Admin", out int? lockErr)
            ?? throw new InvalidOperationException($"Failed to join lock file (Win32 {lockErr}).");
        using var externalAdapter = new WindowsNativeRangeAdapter();
        externalAdapter.RegisterLockFile(externalLockFile, "ext", disposeWithAdapter: false);
        NativeRangeAcquireResult hold = externalAdapter.Acquire(CreateExternalPageLockRequest(kPage));
        Assert.True(hold.Granted && hold.Grant is not null);

        try
        {
            // Calls 14-23: cn.CommandTimeout = 1 -> cn.Execute("UPDATE K SET L = L + 10 WHERE ID = 1", Missing, 129) -> 3218.
            Ok(Put(cn, "CommandTimeout", 1));
            Failure f1 = Fail(Method(cn, "Execute", "UPDATE K SET L = L + 10 WHERE ID = 1", Missing(), 129));
            AssertAdo3218CommandLockFailure(cn, f1);
            ClearConnectionErrors(cn);

            // Calls 35-47: cmd.CommandTimeout = 2 -> cmd.Execute(Missing, Missing, 128) -> 3218.
            AdoCommandObject cmd = CreateAdoCommand();
            Ok(PutRef(cmd, "ActiveConnection", cn));
            Ok(Put(cmd, "CommandText", "UPDATE K SET L = L + 10 WHERE ID = 1"));
            Ok(Put(cmd, "CommandTimeout", 2));
            Failure fCmd = Fail(Method(cmd, "Execute", Missing(), Missing(), 128));
            AssertAdo3218CommandLockFailure(cn, fCmd);
            ClearConnectionErrors(cn);

            // Calls 48-58: cn.CommandTimeout = 0 -> cn.Execute(...) still fails 3218 after lock wait.
            Ok(Put(cn, "CommandTimeout", 0));
            Failure f0 = Fail(Method(cn, "Execute", "UPDATE K SET L = L + 10 WHERE ID = 1", Missing(), 129));
            AssertAdo3218CommandLockFailure(cn, f0);
            ClearConnectionErrors(cn);

            // Non-matching WHERE predicate must NOT block on K's locked page.
            Ok(Method(cn, "Execute", "UPDATE K SET L = L + 10 WHERE ID = 999999", Missing(), 129));

            // Parameterized Command.Execute ("UPDATE K SET L = L + ? WHERE ID = ?") evaluates BoundSelect.ParameterSlot0
            // slots accurately: matching ID = 1 hits 3218 on the locked page; non-matching ID = 999999 succeeds without blocking.
            AdoCommandObject paramCmd = CreateAdoCommand();
            Ok(PutRef(paramCmd, "ActiveConnection", cn));
            Ok(Put(paramCmd, "CommandText", "UPDATE K SET L = L + ? WHERE ID = ?"));
            DispatchObject paramColl = Recover<DispatchObject>(Ok(Get(paramCmd, "Parameters")));
            DispatchObject pDelta = Recover<DispatchObject>(Ok(Method(paramCmd, "CreateParameter", "pDelta", 3, 1, 4, 10)));
            DispatchObject pId = Recover<DispatchObject>(Ok(Method(paramCmd, "CreateParameter", "pId", 3, 1, 4, 1)));
            Ok(Method(paramColl, "Append", pDelta));
            Ok(Method(paramColl, "Append", pId));
            Failure fParam = Fail(Method(paramCmd, "Execute", Missing(), Missing(), 129));
            AssertAdo3218CommandLockFailure(cn, fParam);
            ClearConnectionErrors(cn);

            Ok(Put(pId, "Value", 999999));
            Ok(Method(paramCmd, "Execute", Missing(), Missing(), 129));
        }
        finally
        {
            externalAdapter.Release(hold.Grant!);
        }

        // Retry succeeds when the external OS page lock releases mid-wait (~250ms < ~2.0s retry window).
        NativeRangeAcquireResult timedHold = externalAdapter.Acquire(CreateExternalPageLockRequest(kPage));
        Assert.True(timedHold.Granted && timedHold.Grant is not null);
        var releaseThread = new Thread(() =>
        {
            Thread.Sleep(250);
            externalAdapter.Release(timedHold.Grant!);
        })
        {
            IsBackground = true,
        };
        releaseThread.Start();
        try
        {
            Ok(Method(cn, "Execute", "UPDATE K SET L = L + 10 WHERE ID = 1", Missing(), 129));
        }
        finally
        {
            releaseThread.Join();
        }
    }

    [Fact]
    public void R_oledb_odbc_txn_two_process_Ado_transaction_holds_and_releases_external_laccdb_page_locks()
    {
        // Replay of evidence/r-oledb-odbc/txn-two-process (5e012e129f.a1):
        // ADO BeginTrans + UPDATE holds the OS .laccdb page lock until RollbackTrans / CommitTrans,
        // and nested inner CommitTrans transfers the lock to the outer frame while inner RollbackTrans releases it.
        string path = CopyFixture(RoledbOdbcAccdbSha, ".accdb");

        AdoConnectionObject cn = OpenAceConnection(path);
        ulong itemsPage = FindTableRowPage(cn, "Items");
        Assert.NotEqual(0UL, itemsPage);

        using LockFile probeLockFile = LockFile.Join(path, Environment.MachineName, "Admin", out int? lockErr)
            ?? throw new InvalidOperationException($"Failed to join lock file (Win32 {lockErr}).");
        using var probeAdapter = new WindowsNativeRangeAdapter();
        probeAdapter.RegisterLockFile(probeLockFile, "ext", disposeWithAdapter: false);

        // 1. Outer BeginTrans + UPDATE holds the OS lock until RollbackTrans.
        Assert.Equal(1, Int32Value(Ok(Method(cn, "BeginTrans"))));
        Ok(Method(cn, "Execute", "UPDATE Items SET Txt = 'txA' WHERE ID = 1", Missing(), 129));
        AssertExternalPageLockHeld(probeAdapter, itemsPage, expectedHeld: true);

        Ok(Method(cn, "RollbackTrans"));
        AssertExternalPageLockHeld(probeAdapter, itemsPage, expectedHeld: false);

        // 2. Nested depth 2: inner UPDATE -> inner CommitTrans keeps OS lock until outer CommitTrans.
        Assert.Equal(1, Int32Value(Ok(Method(cn, "BeginTrans"))));
        Assert.Equal(2, Int32Value(Ok(Method(cn, "BeginTrans"))));
        Ok(Method(cn, "Execute", "UPDATE Items SET Txt = 'txA2' WHERE ID = 1", Missing(), 129));
        AssertExternalPageLockHeld(probeAdapter, itemsPage, expectedHeld: true);

        Ok(Method(cn, "CommitTrans")); // depth 2 -> 1: lock stays held
        AssertExternalPageLockHeld(probeAdapter, itemsPage, expectedHeld: true);

        Ok(Method(cn, "CommitTrans")); // depth 1 -> 0: lock released
        AssertExternalPageLockHeld(probeAdapter, itemsPage, expectedHeld: false);

        // 3. Nested depth 2: inner UPDATE -> inner RollbackTrans releases the inner lock while outer txn stays open.
        Assert.Equal(1, Int32Value(Ok(Method(cn, "BeginTrans"))));
        Assert.Equal(2, Int32Value(Ok(Method(cn, "BeginTrans"))));
        Ok(Method(cn, "Execute", "UPDATE Items SET Txt = 'txInnerRb' WHERE ID = 1", Missing(), 129));
        AssertExternalPageLockHeld(probeAdapter, itemsPage, expectedHeld: true);

        Ok(Method(cn, "RollbackTrans")); // depth 2 -> 1: inner lock released
        AssertExternalPageLockHeld(probeAdapter, itemsPage, expectedHeld: false);

        Ok(Method(cn, "RollbackTrans")); // depth 1 -> 0
        AssertExternalPageLockHeld(probeAdapter, itemsPage, expectedHeld: false);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static ulong FindTableRowPage(AdoConnectionObject cn, string tableName)
    {
        var session = cn.OpenSession ?? throw new InvalidOperationException("ADO Connection is not open.");
        var table = session.Sql.Table(tableName) ?? throw new InvalidOperationException($"Table '{tableName}' not found.");
        using TableCursor? cursor = session.Sql.OpenCursor(table, out string? fail);
        Assert.Null(fail);
        Assert.NotNull(cursor);
        Assert.Equal(MoveOutcome.Moved, cursor!.MoveFirst());
        Assert.True(cursor.CurrentRow.HasValue);
        return cursor.CurrentRow!.Value.Page;
    }

    private static NativeRangeRequest CreateExternalPageLockRequest(ulong page) => new()
    {
        RequestId = 1,
        Generation = 1,
        LogicalOwnerId = new LockerId(999999),
        FileSessionIncarnation = 999999,
        TargetHandleOwner = "ext",
        ResourceNamespace = NativeResourceNamespace.LockFile,
        Offset = LockFile.PageLockOffset(page),
        Length = LockFile.PageLockLength,
        SharedOrExclusive = NativeLockMode.Exclusive,
        WaitIntent = NativeWaitIntent.Immediate,
    };

    private static void AssertExternalPageLockHeld(WindowsNativeRangeAdapter probeAdapter, ulong page, bool expectedHeld)
    {
        NativeRangeAcquireResult probe = probeAdapter.Acquire(CreateExternalPageLockRequest(page));
        if (probe.Granted && probe.Grant is not null)
        {
            probeAdapter.Release(probe.Grant);
        }
        Assert.Equal(!expectedHeld, probe.Granted);
    }

    private void AssertAdo3218CommandLockFailure(AdoConnectionObject cn, Failure failure)
    {
        Assert.Equal(unchecked((int)0x80004005), failure.Scode);
        Assert.Equal(AceErrorSource, failure.Source);
        Assert.Equal("Could not update; currently locked.", failure.Description);
        Assert.Equal(5003218, failure.HelpContext);
        Assert.Equal(AdoObject.IidCommand, failure.ErrorInfoIid);
        AssertConnectionSingleError(
            cn,
            unchecked((int)0x80004005),
            "Could not update; currently locked.",
            AceErrorSource,
            "3218",
            -72156238);
    }

    private void AssertConnectionSingleError(
        AdoConnectionObject cn,
        int expectedNumber,
        string expectedDescription,
        string expectedSource,
        string expectedSqlState,
        int expectedNativeError)
    {
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Assert.Equal(1, Int32Value(Ok(Get(errs, "Count"))));
        DispatchObject err = Item(errs, 0);
        Assert.Equal(expectedNumber, Int32Value(Ok(Get(err, "Number"))));
        Assert.Equal(expectedDescription, TextValue(Ok(Get(err, "Description"))));
        Assert.Equal(expectedSource, TextValue(Ok(Get(err, "Source"))));
        Assert.Equal(expectedSqlState, TextValue(Ok(Get(err, "SQLState"))));
        Assert.Equal(expectedNativeError, Int32Value(Ok(Get(err, "NativeError"))));
    }

    private void ClearConnectionErrors(AdoConnectionObject cn)
    {
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Ok(Method(errs, "Clear"));
        Assert.Equal(0, Int32Value(Ok(Get(errs, "Count"))));
    }

    private static void AssertPrimaryTypeLibFlags(InterfaceDecl decl, int expectedSysKind, ushort expectedFlags)
    {
        nint ti = 0;
        Assert.Equal(HResults.S_OK, TypeLibrary.TypeInfoOf(decl, &ti));
        try
        {
            nint lib = 0;
            uint idx = 0;
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint*, uint*, int>)(*(nint**)ti)[18])(ti, &lib, &idx));
            try
            {
                nint attr = 0;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint*, int>)(*(nint**)lib)[7])(lib, &attr));
                try
                {
                    Assert.Equal(expectedSysKind, *(int*)(attr + 20));
                    Assert.Equal(expectedFlags, *(ushort*)(attr + 28));
                }
                finally
                {
                    ((delegate* unmanaged<nint, nint, void>)(*(nint**)lib)[12])(lib, attr);
                }
            }
            finally
            {
                ((delegate* unmanaged<nint, uint>)(*(nint**)lib)[2])(lib);
            }
        }
        finally
        {
            ((delegate* unmanaged<nint, uint>)(*(nint**)ti)[2])(ti);
        }
    }
}
