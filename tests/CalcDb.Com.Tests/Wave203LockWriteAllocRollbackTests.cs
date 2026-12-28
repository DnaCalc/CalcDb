using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Storage;
using CalcDb.Storage.Windows;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 203 Track 2 locking regression tests for <c>R-LOCK-4</c> / <c>R-TXN-1</c>:
/// <list type="bullet">
/// <item><c>evidence/r-lock-3-4-txn/write-alloc-counter-rollback</c> (<c>e2ab27fc67.a1</c> calls a:7-43, b:6-35):
/// <c>SelectRecordsetObject.Update</c> and <c>RecordsetObject.Update</c> acquire and hold an external
/// <c>.laccdb</c>/<c>.ldb</c> page lock on the target <c>FreeMap</c> append page during <c>EditMode.AddNew</c>,
/// transferring it to the workspace transaction until <c>Rollback</c>/<c>CommitTrans</c>, so a concurrent peer's
/// <c>AddNew</c>+<c>Update</c> fails DAO <c>3260</c> (<c>0x800A0CBC</c>, <c>DAO.Recordset</c>) leaving
/// <c>ID = 4</c> uncommitted, and post-rollback inserts produce exact rows <c>(1, "c1"), (2, "c2"),
/// (5, "b-after-rollback"), (6, "a-after-rollback")</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave203LockWriteAllocRollbackTests : ComManagedTestBase
{
    private const string RLock34TxnMainAccdbSha = "d13aa3a9aa41e0498f91377b1d936ddef59367392f9827944b37c17c0a7a6a44";

    [Fact]
    public void Dynaset_addnew_update_in_txn_holds_laccdb_append_page_lock_until_rollback_and_blocks_peer_with_3260()
    {
        // Participant A side of evidence/r-lock-3-4-txn/write-alloc-counter-rollback (e2ab27fc67.a1 calls a:7-23):
        // BeginTrans -> AddNew (ID=3) -> Update -> Close holds the real OS .laccdb byte-range lock on C's
        // FreeMap append page across Recordset.Close() until Workspace.Rollback() releases it.
        string pathA = CopyFixture(RLock34TxnMainAccdbSha, "w203-alloc-rollback-a.accdb");
        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DispatchObject wsA = Item(Recover<DispatchObject>(Ok(Get(engA, "Workspaces"))), 0);
        DatabaseObject dbA = OpenDaoPath(pathA, exclusive: false, readOnly: false, engine: engA);

        try
        {
            ulong cAppendPage = FindFirstFreePage(dbA, "C");
            Assert.NotEqual(0UL, cAppendPage);

            using LockFile probeLockFile = LockFile.Join(pathA, Environment.MachineName, "admin", out int? lockErr)
                ?? throw new InvalidOperationException($"Failed to join lock file (Win32 {lockErr}).");
            using var probeAdapter = new WindowsNativeRangeAdapter();
            probeAdapter.RegisterLockFile(probeLockFile, "ext", disposeWithAdapter: false);

            AssertExternalPageLockHeld(probeAdapter, cAppendPage, expectedHeld: false);

            Ok(Method(wsA, "BeginTrans"));
            DispatchObject a1 = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "SELECT * FROM C", DbOpenDynaset)));
            DispatchObject a1fl = Recover<DispatchObject>(Ok(Get(a1, "Fields")));
            DispatchObject a1Id = Item(a1fl, "ID");
            DispatchObject a1V = Item(a1fl, "V");
            Ok(Method(a1, "AddNew"));
            Assert.Equal(3, Int32Value(Ok(Get(a1Id, "Value"))));
            Ok(Put(a1V, "Value", "a-in-txn"));
            Ok(Method(a1, "Update"));
            Assert.Equal(1, Int32Value(Ok(Get(a1Id, "Value"))));
            AssertExternalPageLockHeld(probeAdapter, cAppendPage, expectedHeld: true);

            // Closing the recordset while the transaction is still open MUST keep the OS page lock held!
            Ok(Method(a1, "Close"));
            AssertExternalPageLockHeld(probeAdapter, cAppendPage, expectedHeld: true);

            // Rollback releases the transaction OS page lock!
            Ok(Method(wsA, "Rollback"));
            AssertExternalPageLockHeld(probeAdapter, cAppendPage, expectedHeld: false);
        }
        finally
        {
            Ok(Method(dbA, "Close"));
        }

        // Participant B side of evidence/r-lock-3-4-txn/write-alloc-counter-rollback (e2ab27fc67.a1 calls b:6-35):
        // While an external OS peer holds the .laccdb exclusive byte-range lock on C's FreeMap append page,
        // b1.AddNew allocates ID=3, b1.Update fails DAO 3260 (0x800A0CBC, DAO.Recordset) leaving b1ID == 3
        // (uncommitted). After peer releases the lock, b2.AddNew allocates ID=4 and commits cleanly without
        // leaving any row for b-implicit.
        string pathB = CopyFixture(RLock34TxnMainAccdbSha, "w203-alloc-rollback-b.accdb");
        DBEngineObject engB = CreateDaoEngine(fresh: true);
        Ok(Method(engB, "SetOption", 57, 1));
        Ok(Method(engB, "SetOption", 63, 5));
        DatabaseObject dbB = OpenDaoPath(pathB, exclusive: false, readOnly: false, engine: engB);

        try
        {
            ulong cAppendPage = FindFirstFreePage(dbB, "C");
            Assert.NotEqual(0UL, cAppendPage);

            using LockFile peerLockFile = LockFile.Join(pathB, Environment.MachineName, "admin", out int? lockErr)
                ?? throw new InvalidOperationException($"Failed to join lock file (Win32 {lockErr}).");
            using var peerAdapter = new WindowsNativeRangeAdapter();
            peerAdapter.RegisterLockFile(peerLockFile, "peer", disposeWithAdapter: false);

            NativeRangeAcquireResult peerHold = peerAdapter.Acquire(CreateExternalPageLockRequest(cAppendPage, "peer"));
            Assert.True(peerHold.Granted);
            Assert.NotNull(peerHold.Grant);

            try
            {
                DispatchObject b1 = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT * FROM C", DbOpenDynaset)));
                DispatchObject b1fl = Recover<DispatchObject>(Ok(Get(b1, "Fields")));
                DispatchObject b1Id = Item(b1fl, "ID");
                DispatchObject b1V = Item(b1fl, "V");
                Ok(Method(b1, "AddNew"));
                Assert.Equal(3, Int32Value(Ok(Get(b1Id, "Value"))));
                Ok(Put(b1V, "Value", "b-implicit"));

                Failure blocked = Fail(Method(b1, "Update"));
                Assert.Equal(FailureKind.Dao, blocked.Kind);
                Assert.Equal(3260, blocked.Number);
                Assert.Equal(unchecked((int)0x800A0CBC), blocked.Scode);
                Assert.Equal("DAO.Recordset", blocked.Source);
                // EditMode remains AddNew so b1ID still reads 3 (matching e2ab27fc67.a1 call b:17).
                Assert.Equal(3, Int32Value(Ok(Get(b1Id, "Value"))));
                Ok(Method(b1, "Close"));
            }
            finally
            {
                peerAdapter.Release(peerHold.Grant!);
            }

            // Once peer releases the lock, b2.AddNew gets next AutoNumber (4) and Update succeeds;
            // no "b-implicit" row was persisted.
            DispatchObject b2 = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT * FROM C", DbOpenDynaset)));
            DispatchObject b2fl = Recover<DispatchObject>(Ok(Get(b2, "Fields")));
            DispatchObject b2Id = Item(b2fl, "ID");
            DispatchObject b2V = Item(b2fl, "V");
            Ok(Method(b2, "AddNew"));
            Assert.Equal(4, Int32Value(Ok(Get(b2Id, "Value"))));
            Ok(Put(b2V, "Value", "b-after-rollback"));
            Ok(Method(b2, "Update"));
            Assert.Equal(1, Int32Value(Ok(Get(b2Id, "Value"))));
            Ok(Method(b2, "Close"));

            Assert.Equal(
                [(1, "c1"), (2, "c2"), (4, "b-after-rollback")],
                ReadCRows(dbB));
        }
        finally
        {
            Ok(Method(dbB, "Close"));
        }
    }

    [Fact]
    public void Table_type_addnew_update_in_txn_holds_laccdb_append_page_lock_until_commit_and_blocks_peer_with_3260()
    {
        // Companion check for RecordsetObject (dbOpenTable=1) AddNew+Update inside BeginTrans -> CommitTrans.
        string path = CopyFixture(RLock34TxnMainAccdbSha, "w203-table-addnew-commit.accdb");
        DBEngineObject engA = CreateDaoEngine(fresh: true);
        Ok(Method(engA, "SetOption", 57, 1));
        Ok(Method(engA, "SetOption", 63, 5));
        DispatchObject wsA = Item(Recover<DispatchObject>(Ok(Get(engA, "Workspaces"))), 0);
        DatabaseObject dbA = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);

        try
        {
            ulong cAppendPage = FindFirstFreePage(dbA, "C");
            Assert.NotEqual(0UL, cAppendPage);

            using LockFile probeLockFile = LockFile.Join(path, Environment.MachineName, "admin", out int? lockErr)
                ?? throw new InvalidOperationException($"Failed to join lock file (Win32 {lockErr}).");
            using var probeAdapter = new WindowsNativeRangeAdapter();
            probeAdapter.RegisterLockFile(probeLockFile, "ext", disposeWithAdapter: false);

            // 1. Table-type AddNew+Update inside BeginTrans holds OS page lock across Close until CommitTrans.
            Ok(Method(wsA, "BeginTrans"));
            DispatchObject ta = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "C", DbOpenTable)));
            DispatchObject tafl = Recover<DispatchObject>(Ok(Get(ta, "Fields")));
            Ok(Method(ta, "AddNew"));
            Assert.Equal(3, Int32Value(Ok(Get(Item(tafl, "ID"), "Value"))));
            Ok(Put(Item(tafl, "V"), "Value", "a-table-commit"));
            Ok(Method(ta, "Update"));
            Ok(Method(ta, "Close"));
            AssertExternalPageLockHeld(probeAdapter, cAppendPage, expectedHeld: true);

            Ok(Method(wsA, "CommitTrans"));
            AssertExternalPageLockHeld(probeAdapter, cAppendPage, expectedHeld: false);

            // 2. While external OS peer holds the page lock, Table-type AddNew+Update fails DAO 3260.
            NativeRangeAcquireResult peerHold = probeAdapter.Acquire(CreateExternalPageLockRequest(cAppendPage, "ext"));
            Assert.True(peerHold.Granted);
            try
            {
                DispatchObject tb = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "C", DbOpenTable)));
                DispatchObject tbfl = Recover<DispatchObject>(Ok(Get(tb, "Fields")));
                Ok(Method(tb, "AddNew"));
                Assert.Equal(4, Int32Value(Ok(Get(Item(tbfl, "ID"), "Value"))));
                Ok(Put(Item(tbfl, "V"), "Value", "b-blocked"));
                Failure blocked = Fail(Method(tb, "Update"));
                Assert.Equal(3260, blocked.Number);
                Assert.Equal("DAO.Recordset", blocked.Source);
                Assert.Equal(4, Int32Value(Ok(Get(Item(tbfl, "ID"), "Value"))));
                Ok(Method(tb, "Close"));
            }
            finally
            {
                probeAdapter.Release(peerHold.Grant!);
            }

            Assert.Equal(
                [(1, "c1"), (2, "c2"), (3, "a-table-commit")],
                ReadCRows(dbA));
        }
        finally
        {
            Ok(Method(dbA, "Close"));
        }
    }

    private static ulong FindFirstFreePage(DatabaseObject db, string tableName)
    {
        var entry = db.Catalog.LocalTables(db.Format)
            .Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        var table = db.Definition(entry, out _)
            ?? throw new InvalidOperationException($"TableDef '{tableName}' could not be read.");
        Assert.True(db.Session.TryFindFirstFreeDataPage(table, overlay: null, out ulong page));
        return page;
    }

    private static NativeRangeRequest CreateExternalPageLockRequest(ulong page, string owner) => new()
    {
        RequestId = 1,
        Generation = 1,
        LogicalOwnerId = new LockerId(999999),
        FileSessionIncarnation = 999999,
        TargetHandleOwner = owner,
        ResourceNamespace = NativeResourceNamespace.LockFile,
        Offset = LockFile.PageLockOffset(page),
        Length = LockFile.PageLockLength,
        SharedOrExclusive = NativeLockMode.Exclusive,
        WaitIntent = NativeWaitIntent.Immediate,
    };

    private static void AssertExternalPageLockHeld(WindowsNativeRangeAdapter probeAdapter, ulong page, bool expectedHeld)
    {
        NativeRangeAcquireResult probe = probeAdapter.Acquire(CreateExternalPageLockRequest(page, "ext"));
        if (probe.Granted && probe.Grant is not null)
        {
            probeAdapter.Release(probe.Grant);
        }
        Assert.Equal(!expectedHeld, probe.Granted);
    }

    private List<(int Id, string V)> ReadCRows(DatabaseObject db)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, V FROM C ORDER BY ID", DbOpenSnapshot)));
        try
        {
            var rows = new List<(int, string)>();
            while (!BoolValue(Ok(Get(rs, "EOF"))))
            {
                DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
                int id = Int32Value(Ok(Get(Item(flds, 0), "Value")));
                string v = TextValue(Ok(Get(Item(flds, 1), "Value")));
                rows.Add((id, v));
                Ok(Method(rs, "MoveNext"));
            }
            return rows;
        }
        finally
        {
            Ok(Method(rs, "Close"));
        }
    }
}
