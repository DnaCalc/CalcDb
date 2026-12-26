using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 179 Track 2 regression tests for cross-process <c>dbPageTimeout</c> (5000 ms) staleness, targeted write-path
/// page refresh, and external OS <c>3260</c> lock-conflict page invalidation:
/// <list type="bullet">
/// <item><c>evidence/r-lock-3-4-txn/txn-nest-observed</c> (<c>2a302d376e.a1</c> calls b:24-b:31): <c>OpenRecordset</c>
/// keeps clean cached pages stale within <c>dbPageTimeout</c> without <c>DBEngine.Idle(8)</c>.</item>
/// <item><c>evidence/r-lock-3-4-txn/txn-multi-two-files</c> (<c>ad5b7e5587.a1</c> calls b:21-b:36): multi-file cached
/// pages stay stale across <c>OpenRecordset</c> within <c>dbPageTimeout</c>.</item>
/// <item><c>evidence/r-lock-3-4-txn/txn-local-xproc-other-table</c> (<c>05adce458b.a1</c> calls a:18-a:42): targeted
/// writes to <c>T</c> (<c>UPDATE T</c> / <c>Edit</c>) after an external OS write to <c>U</c> refresh only <c>T</c>'s
/// pages, leaving <c>U</c> cached stale within <c>dbPageTimeout</c>, while a subsequent <c>DBEngine.Idle(8)</c> or
/// <c>dbPageTimeout</c> expiry refreshes <c>U</c>.</item>
/// <item><c>evidence/r-lock-3-4-txn/txn-local-xproc-same-page</c> (<c>ff443b90ec.a1</c> calls b:18, b:40, b:118) and
/// <c>evidence/r-lock-3-4-txn/txn-local-xproc-same-row</c> (<c>c23d2fb770.a1</c> calls b:18, b:40): an external OS
/// <c>3260</c> page-lock conflict invalidates the conflicted page on the next <c>OpenRecordset</c> even within
/// <c>dbPageTimeout</c> while leaving unrelated cached tables stale.</item>
/// <item><c>evidence/r-txn-1b/xproc-uncommitted-ddl</c> (calls b:49 vs b:58): an externally committed table stays
/// invisible (<c>3078</c>) on <c>OpenRecordset</c> within <c>dbPageTimeout</c> until <c>DBEngine.Idle(8)</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave179ComXprocPageTimeoutStalenessTests : ComManagedTestBase
{
    private const string RLock34TxnMainAccdbSha = "d13aa3a9aa41e0498f91377b1d936ddef59367392f9827944b37c17c0a7a6a44";
    private const string RLock34TxnSecondAccdbSha = "18c9562d14846b53ce9ba204b6bd2ed4b2bfb564fb43910f624d6135ced93847";
    private const string RTxn1bMainAccdbSha = "cde7b712cc54e824851b29bf6e711b875a9018edb83b623b81a13a3798799ddb";

    [Fact]
    public void OpenRecordset_within_page_timeout_keeps_cached_pages_stale_on_external_os_write_then_refreshes_on_idle8_or_timeout()
    {
        // evidence/r-lock-3-4-txn/txn-nest-observed (2a302d376e.a1 calls b:24-b:31),
        // evidence/r-lock-3-4-txn/txn-multi-two-files (ad5b7e5587.a1 calls b:21-b:36),
        // evidence/r-q-cat-txn-lock/txn-view-refresh-boundary (02e7d081f1.a1 calls b:35-b:90):
        string mainPath = CopyFixture(RLock34TxnMainAccdbSha, "w179-main.accdb");
        string secondPath = CopyFixture(RLock34TxnSecondAccdbSha, "w179-second.accdb");

        DBEngineObject engReader = CreateDaoEngine(fresh: true);
        DatabaseObject dbMain = OpenDaoPath(mainPath, exclusive: false, readOnly: false, engine: engReader);
        DatabaseObject dbSecond = OpenDaoPath(secondPath, exclusive: false, readOnly: false, engine: engReader);

        // Prime both files' data pages into reader's PageCache.
        Assert.Equal(10, ReadSingleInt32(dbMain, "SELECT N FROM T WHERE ID = 1"));
        Assert.Equal(100, ReadSingleInt32(dbSecond, "SELECT N FROM T2 WHERE ID = 1"));

        // External OS process commits updates to both files (bypassing reader's process-local coordinator).
        CommitExternalOsSql(mainPath, "UPDATE T SET N = N + 1000 WHERE ID = 1");
        CommitExternalOsSql(secondPath, "UPDATE T2 SET N = N + 1000 WHERE ID = 1");

        // Within dbPageTimeout (< 5000 ms) and without Idle(8): OpenRecordset reads cached values 10 and 100.
        // Use 1000 ms advance so up to ~3.5 s of CommitExternalOsSql wall time under load still stays < 5000 ms.
        dbMain.Session.AdvanceDiskRefreshClockForTest(1000);
        dbSecond.Session.AdvanceDiskRefreshClockForTest(1000);
        Assert.Equal(10, ReadSingleInt32(dbMain, "SELECT N FROM T WHERE ID = 1"));
        Assert.Equal(100, ReadSingleInt32(dbSecond, "SELECT N FROM T2 WHERE ID = 1"));

        // Inside an active transaction (Depth > 0), OpenRecordset does not run depth-0 PageTimeout refresh.
        DispatchObject wsReader = Item(Recover<DispatchObject>(Ok(Get(engReader, "Workspaces"))), 0);
        Ok(Method(wsReader, "BeginTrans"));
        dbMain.Session.AdvanceDiskRefreshClockForTest(4500); // total 5500 ms >= 5000 ms
        Assert.Equal(10, ReadSingleInt32(dbMain, "SELECT N FROM T WHERE ID = 1"));
        Ok(Method(wsReader, "Rollback"));

        // At depth 0 once dbPageTimeout (>= 5000 ms) has expired, OpenRecordset refreshes dbMain without Idle(8).
        Assert.Equal(1010, ReadSingleInt32(dbMain, "SELECT N FROM T WHERE ID = 1"));
        // dbSecond is still at 1000 ms (+ setup < 5000 ms) -> stays 100 until DBEngine.Idle(8).
        Assert.Equal(100, ReadSingleInt32(dbSecond, "SELECT N FROM T2 WHERE ID = 1"));

        // Explicit DBEngine.Idle(8) refreshes dbSecond immediately.
        Ok(Method(engReader, "Idle", 8));
        Assert.Equal(1100, ReadSingleInt32(dbSecond, "SELECT N FROM T2 WHERE ID = 1"));

        Ok(Method(dbSecond, "Close"));
        Ok(Method(dbMain, "Close"));
    }

    [Fact]
    public void Targeted_write_to_T_after_external_os_write_to_U_keeps_U_stale_until_idle8_or_page_timeout()
    {
        // evidence/r-lock-3-4-txn/txn-local-xproc-other-table (05adce458b.a1 calls a:18-a:42):
        // Part A: exact 05adce458b.a1 rollback sequence + subsequent Idle(8).
        string pathA = CopyFixture(RLock34TxnMainAccdbSha, "w179-other-table-a.accdb");
        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DatabaseObject dbA = OpenDaoPath(pathA, exclusive: false, readOnly: false, engine: engA);
        DispatchObject wsA = Item(Recover<DispatchObject>(Ok(Get(engA, "Workspaces"))), 0);

        // A commits T -> 1010, external peer commits U -> 6; A then reads U (uncached -> caches U = 6).
        Ok(Method(wsA, "BeginTrans"));
        Ok(Method(dbA, "Execute", "UPDATE T SET N = N + 1000 WHERE ID = 1", 128));
        Ok(Method(wsA, "CommitTrans"));
        CommitExternalOsSql(pathA, "UPDATE U SET N = N + 5 WHERE ID = 1");
        Assert.Equal(1010, ReadSingleInt32(dbA, "SELECT N FROM T WHERE ID = 1"));
        Assert.Equal(6, ReadSingleInt32(dbA, "SELECT N FROM U WHERE ID = 1"));

        // A starts a second txn on T (triggers targeted RefreshTableBeforeWrite("T") & external page lock refresh),
        // external peer commits U -> 11, A rolls back T.
        Ok(Method(wsA, "BeginTrans"));
        Ok(Method(dbA, "Execute", "UPDATE T SET N = N + 1000 WHERE ID = 1", 128));
        CommitExternalOsSql(pathA, "UPDATE U SET N = N + 5 WHERE ID = 1");
        Ok(Method(wsA, "Rollback"));

        // Call a:42: U stays cached at 6 within dbPageTimeout without Idle(8).
        Assert.Equal(1010, ReadSingleInt32(dbA, "SELECT N FROM T WHERE ID = 1"));
        Assert.Equal(6, ReadSingleInt32(dbA, "SELECT N FROM U WHERE ID = 1"));

        // Subsequent DBEngine.Idle(8) MUST still refresh U to 11 even though targeted refreshes ran on T.
        Ok(Method(engA, "Idle", 8));
        Assert.Equal(11, ReadSingleInt32(dbA, "SELECT N FROM U WHERE ID = 1"));
        Ok(Method(dbA, "Close"));

        // Part B: committed UPDATE T + Edit/Update on T after external write to U overwrites local page 0 & mtime,
        // yet U stays cached at 6 within dbPageTimeout and MUST refresh to 11 on PageTimeout expiry without Idle(8).
        string pathB = CopyFixture(RLock34TxnMainAccdbSha, "w179-other-table-b.accdb");
        DBEngineObject engB = CreateDaoEngine(fresh: true);
        DatabaseObject dbB = OpenDaoPath(pathB, exclusive: false, readOnly: false, engine: engB);

        // Cache U = 6 and T = 10.
        CommitExternalOsSql(pathB, "UPDATE U SET N = N + 5 WHERE ID = 1");
        Assert.Equal(10, ReadSingleInt32(dbB, "SELECT N FROM T WHERE ID = 1"));
        Assert.Equal(6, ReadSingleInt32(dbB, "SELECT N FROM U WHERE ID = 1"));

        // External peer commits U = 11.
        CommitExternalOsSql(pathB, "UPDATE U SET N = N + 5 WHERE ID = 1");

        // Local committed UPDATE T + pessimistic Edit/Update on T (refreshes T's pages and writes new page 0 to disk).
        Ok(Method(dbB, "Execute", "UPDATE T SET N = N + 1000 WHERE ID = 1", 128));
        DispatchObject rsEdit = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT * FROM T WHERE ID = 1", DbOpenDynaset, 0, 2)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rsEdit, "Fields")));
        DispatchObject vFld = Item(flds, "V");
        Ok(Method(rsEdit, "Edit"));
        Ok(Put(vFld, "Value", 77));
        Ok(Method(rsEdit, "Update"));
        Ok(Method(rsEdit, "Close"));

        // Within dbPageTimeout: T reflects local writes (1010, 77), while U stays cached at 6!
        Assert.Equal(1010, ReadSingleInt32(dbB, "SELECT N FROM T WHERE ID = 1"));
        Assert.Equal(77, ReadSingleInt32(dbB, "SELECT V FROM T WHERE ID = 1"));
        Assert.Equal(6, ReadSingleInt32(dbB, "SELECT N FROM U WHERE ID = 1"));

        // Once dbPageTimeout (>= 5000 ms) expires, full refresh still triggers despite local page-0 write -> U = 11!
        dbB.Session.AdvanceDiskRefreshClockForTest(5000);
        Assert.Equal(11, ReadSingleInt32(dbB, "SELECT N FROM U WHERE ID = 1"));
        Ok(Method(dbB, "Close"));
    }

    [Fact]
    public void External_os_3260_conflict_invalidates_only_conflicted_page_within_page_timeout_leaving_unrelated_table_stale()
    {
        // evidence/r-lock-3-4-txn/txn-local-xproc-same-page (ff443b90ec.a1 calls b:18, b:40, b:118),
        // evidence/r-lock-3-4-txn/txn-local-xproc-same-row (c23d2fb770.a1 calls b:18, b:40):
        // Two independent unpooled engines sharing .laccdb OS byte-range locks.
        string path = CopyFixture(RLock34TxnMainAccdbSha, "w179-same-page-conflict.accdb");

        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DBEngineObject engB = CreateDaoEngine(fresh: true);
        Ok(Method(engB, "SetOption", 57, 1));
        Ok(Method(engB, "SetOption", 63, 5));

        DatabaseObject dbA = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);
        DispatchObject wsA = Item(Recover<DispatchObject>(Ok(Get(engA, "Workspaces"))), 0);
        DatabaseObject dbB = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);

        // Prime both T (ID=1 -> 10) and U (ID=1 -> 1) in B's PageCache.
        Assert.Equal(10, ReadSingleInt32(dbB, "SELECT N FROM T WHERE ID = 1"));
        Assert.Equal(1, ReadSingleInt32(dbB, "SELECT N FROM U WHERE ID = 1"));

        // A holds OS page locks on T (ID=1) and U (ID=1) inside a transaction.
        Ok(Method(wsA, "BeginTrans"));
        Ok(Method(dbA, "Execute", "UPDATE T SET N = N + 1000 WHERE ID = 1", 128));
        Ok(Method(dbA, "Execute", "UPDATE U SET N = N + 5 WHERE ID = 1", 128));

        // B tries to update ID=2 (same page as ID=1) -> DAO 3260 external OS page-lock conflict.
        Failure lockFail = Fail(Method(dbB, "Execute", "UPDATE T SET V = V + 5 WHERE ID = 2", 128));
        Assert.Equal(FailureKind.Dao, lockFail.Kind);
        Assert.Equal(3260, lockFail.Number);

        // A commits both T (1010) and U (6) to disk and releases locks.
        Ok(Method(wsA, "CommitTrans"));

        // Within dbPageTimeout (< 5000 ms) and without Idle(8):
        // B's conflicted page in T refreshes immediately (1010), while unrelated table U stays cached stale (1).
        Assert.Equal(1010, ReadSingleInt32(dbB, "SELECT N FROM T WHERE ID = 1"));
        Assert.Equal(1, ReadSingleInt32(dbB, "SELECT N FROM U WHERE ID = 1"));

        // After DBEngine.Idle(8), B observes A's committed update to U (6).
        Ok(Method(engB, "Idle", 8));
        Assert.Equal(6, ReadSingleInt32(dbB, "SELECT N FROM U WHERE ID = 1"));

        Ok(Method(dbB, "Close"));
        Ok(Method(dbA, "Close"));
    }

    [Fact]
    public void External_os_committed_create_table_stays_3078_on_OpenRecordset_within_page_timeout_until_idle8()
    {
        // evidence/r-txn-1b/xproc-uncommitted-ddl (calls b:49 vs b:58):
        string path = CopyFixture(RTxn1bMainAccdbSha, "w179-xproc-ddl.accdb");
        DBEngineObject engReader = CreateDaoEngine(fresh: true);
        DatabaseObject dbReader = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engReader);

        CommitExternalOsSql(
            path,
            "CREATE TABLE Y (ID LONG CONSTRAINT PK_Y PRIMARY KEY)",
            "INSERT INTO Y (ID) VALUES (1)");

        // Within dbPageTimeout without Idle(8): OpenRecordset("SELECT ID FROM Y", 4) fails DAO 3078.
        Failure beforeIdle = Fail(Method(dbReader, "OpenRecordset", "SELECT ID FROM Y", DbOpenSnapshot));
        Assert.Equal(FailureKind.Dao, beforeIdle.Kind);
        Assert.Equal(3078, beforeIdle.Number);

        // After DBEngine.Idle(8): OpenRecordset("SELECT ID FROM Y", 4) succeeds and returns 1.
        Ok(Method(engReader, "Idle", 8));
        Assert.Equal(1, ReadSingleInt32(dbReader, "SELECT ID FROM Y"));

        Ok(Method(dbReader, "Close"));
    }

    private int ReadSingleInt32(DatabaseObject db, string sql)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", sql, DbOpenSnapshot)));
        try
        {
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            DispatchObject field = Item(fields, 0);
            return Int32Value(Ok(Get(field, "Value")));
        }
        finally
        {
            Ok(Method(rs, "Close"));
        }
    }

    private void CommitExternalOsSql(string sharedPath, params string[] statements)
    {
        // Execute against a separate staging file and overwrite sharedPath through a raw OS FileStream so the
        // reader's process-local InProcessFileCoordinator receives zero notifications, matching a peer OS process.
        string stagingPath = TempPath(".accdb");
        using (var src = new FileStream(sharedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var dst = new FileStream(stagingPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            src.CopyTo(dst);
        }

        DBEngineObject engExternal = CreateDaoEngine(fresh: true);
        DatabaseObject dbStaging = OpenDaoPath(stagingPath, exclusive: false, readOnly: false, engine: engExternal);
        DispatchObject wsExternal = Item(Recover<DispatchObject>(Ok(Get(engExternal, "Workspaces"))), 0);
        Ok(Method(wsExternal, "BeginTrans"));
        foreach (string sql in statements)
        {
            Ok(Method(dbStaging, "Execute", sql, 128));
        }
        Ok(Method(wsExternal, "CommitTrans"));
        Ok(Method(dbStaging, "Close"));

        byte[] committedImage = File.ReadAllBytes(stagingPath);
        using (var fs = new FileStream(sharedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            fs.Position = 0;
            fs.Write(committedImage, 0, committedImage.Length);
            fs.SetLength(committedImage.Length);
            fs.Flush(flushToDisk: true);
        }
    }

    [Fact]
    public void Idle8_after_local_then_external_os_write_does_not_loop_spurious_refreshes()
    {
        // Gate 4 Finding 1: once an external OS write following a local write has been fully refreshed by Idle(8),
        // a second Idle(8) with no new external write must NOT trigger another full cache wipe / ExternalCatalogEpoch bump.
        string path = CopyFixture(RLock34TxnMainAccdbSha, "w179-finding1-no-spurious-loop.accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);

        Ok(Method(db, "Execute", "UPDATE T SET N = N + 1000 WHERE ID = 1", 128));
        CommitExternalOsSql(path, "UPDATE U SET N = N + 5 WHERE ID = 1");

        int epochBeforeFirstIdle = db.ExternalCatalogEpoch;
        Ok(Method(eng, "Idle", 8));
        int epochAfterFirstIdle = db.ExternalCatalogEpoch;
        Assert.Equal(epochBeforeFirstIdle + 1, epochAfterFirstIdle);
        Assert.Equal(6, ReadSingleInt32(db, "SELECT N FROM U WHERE ID = 1"));

        // Second Idle(8) with zero new writes: must not bump ExternalCatalogEpoch or refresh again.
        Assert.False(db.Session.RefreshExternallyModifiedPages(filterPages: null));
        Ok(Method(eng, "Idle", 8));
        Assert.Equal(epochAfterFirstIdle, db.ExternalCatalogEpoch);

        // A genuinely new external OS write IS still detected after the quiet Idle(8).
        CommitExternalOsSql(path, "UPDATE U SET N = N + 5 WHERE ID = 1");
        Ok(Method(eng, "Idle", 8));
        Assert.Equal(epochAfterFirstIdle + 1, db.ExternalCatalogEpoch);
        Assert.Equal(11, ReadSingleInt32(db, "SELECT N FROM U WHERE ID = 1"));

        Ok(Method(db, "Close"));
    }

    [Fact]
    public void Mixed_inproc_peer_write_and_external_os_write_still_refreshes_target_table_before_update()
    {
        // Gate 4 Finding 2: an in-process peer write to U (queueing page 0 in InProcessFileCoordinator) followed by
        // an external OS write to T must NOT suppress DetectExternalOsWrite during RefreshTableBeforeWrite("T").
        string path = CopyFixture(RLock34TxnMainAccdbSha, "w179-finding2-mixed-inproc-xproc.accdb");
        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DBEngineObject engB = CreateDaoEngine(fresh: true);
        DatabaseObject dbA = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);
        DatabaseObject dbB = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);

        // Prime T (N=10, V=0) and U (N=1) in dbA's cache.
        Assert.Equal(10, ReadSingleInt32(dbA, "SELECT N FROM T WHERE ID = 1"));
        Assert.Equal(1, ReadSingleInt32(dbA, "SELECT N FROM U WHERE ID = 1"));

        // In-process peer dbB commits to U -> queues page 0 + U's page on dbA's coordinator.
        Ok(Method(dbB, "Execute", "UPDATE U SET N = N + 5 WHERE ID = 1", 128));
        // External OS process commits to T (ID=1: N = 1010).
        CommitExternalOsSql(path, "UPDATE T SET N = N + 1000 WHERE ID = 1");

        // dbA executes UPDATE T SET V = V + 5 WHERE ID = 1: must refresh T from disk first so N=1010 is preserved!
        Ok(Method(dbA, "Execute", "UPDATE T SET V = V + 5 WHERE ID = 1", 128));
        Assert.Equal(1010, ReadSingleInt32(dbA, "SELECT N FROM T WHERE ID = 1"));
        Assert.Equal(5, ReadSingleInt32(dbA, "SELECT V FROM T WHERE ID = 1"));

        // Unrelated table U remains stale (1) in dbA until Idle(8).
        Assert.Equal(1, ReadSingleInt32(dbA, "SELECT N FROM U WHERE ID = 1"));
        Ok(Method(engA, "Idle", 8));
        Assert.Equal(6, ReadSingleInt32(dbA, "SELECT N FROM U WHERE ID = 1"));

        Ok(Method(dbB, "Close"));
        Ok(Method(dbA, "Close"));
    }

    [Fact]
    public void Repeated_targeted_writes_to_T_within_same_external_epoch_preserve_T_edit_context_and_keep_U_stale()
    {
        // Gate 4 Finding 3: after one external OS write to U, repeated targeted writes to T within dbPageTimeout
        // must refresh T's pages only once for that external epoch rather than retiring T's edit context on every write.
        string path = CopyFixture(RLock34TxnMainAccdbSha, "w179-finding3-epoch-dedup.accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);

        Assert.Equal(10, ReadSingleInt32(db, "SELECT N FROM T WHERE ID = 1"));
        Assert.Equal(1, ReadSingleInt32(db, "SELECT N FROM U WHERE ID = 1"));
        ulong tTableDefPage = (ulong)(uint)db.Catalog.LocalTables(db.Format).Single(e => e.Name == "T").Id;

        // External OS process commits U -> 6.
        CommitExternalOsSql(path, "UPDATE U SET N = N + 5 WHERE ID = 1");

        // First write to T observes the external epoch and refreshes T's pages once.
        Ok(Method(db, "Execute", "UPDATE T SET V = V + 1 WHERE ID = 1", 128));
        // Second targeted refresh on T's TableDef/page 0 within the same external epoch is a no-op (returns false).
        Assert.False(db.Session.RefreshExternallyModifiedPages(filterPages: [0UL, tTableDefPage]));
        Ok(Method(db, "Execute", "UPDATE T SET V = V + 1 WHERE ID = 1", 128));
        Assert.Equal(2, ReadSingleInt32(db, "SELECT V FROM T WHERE ID = 1"));

        // U stays cached stale (1) until PageTimeout expiry, then refreshes to 6.
        Assert.Equal(1, ReadSingleInt32(db, "SELECT N FROM U WHERE ID = 1"));
        db.Session.AdvanceDiskRefreshClockForTest(5000);
        Assert.Equal(6, ReadSingleInt32(db, "SELECT N FROM U WHERE ID = 1"));

        Ok(Method(db, "Close"));
    }

    [Fact]
    public void External_os_3260_conflict_followed_by_uncoordinated_os_commit_refreshes_T_and_preserves_U_until_page_timeout()
    {
        // Gate 4 Finding 5.3: exercise RefreshConflictInvalidatedPages detecting an uncoordinated external OS commit
        // (bypassing InProcessFileCoordinator) after a 3260 conflict on T, keeping U stale until PageTimeout expiry.
        string path = CopyFixture(RLock34TxnMainAccdbSha, "w179-finding5-uncoord-conflict.accdb");
        DBEngineObject engHolder = CreateDaoEngine(fresh: true);
        DBEngineObject engReader = CreateDaoEngine(fresh: true);
        Ok(Method(engReader, "SetOption", 57, 1));
        Ok(Method(engReader, "SetOption", 63, 5));

        DatabaseObject dbHolder = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engHolder);
        DispatchObject wsHolder = Item(Recover<DispatchObject>(Ok(Get(engHolder, "Workspaces"))), 0);
        DatabaseObject dbReader = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engReader);

        Assert.Equal(10, ReadSingleInt32(dbReader, "SELECT N FROM T WHERE ID = 1"));
        Assert.Equal(1, ReadSingleInt32(dbReader, "SELECT N FROM U WHERE ID = 1"));

        // Holder locks T's data page; reader hits external OS 3260 conflict on T's page, then holder rolls back.
        Ok(Method(wsHolder, "BeginTrans"));
        Ok(Method(dbHolder, "Execute", "UPDATE T SET N = N + 1000 WHERE ID = 1", 128));
        Failure lockFail = Fail(Method(dbReader, "Execute", "UPDATE T SET V = V + 5 WHERE ID = 2", 128));
        Assert.Equal(FailureKind.Dao, lockFail.Kind);
        Assert.Equal(3260, lockFail.Number);
        Ok(Method(wsHolder, "Rollback"));
        Ok(Method(dbHolder, "Close"));

        // Uncoordinated external OS process commits BOTH T (1010) and U (6).
        CommitExternalOsSql(
            path,
            "UPDATE T SET N = N + 1000 WHERE ID = 1",
            "UPDATE U SET N = N + 5 WHERE ID = 1");

        // Within dbPageTimeout without Idle(8): conflicted T refreshes immediately (1010) while U stays stale (1).
        Assert.Equal(1010, ReadSingleInt32(dbReader, "SELECT N FROM T WHERE ID = 1"));
        Assert.Equal(1, ReadSingleInt32(dbReader, "SELECT N FROM U WHERE ID = 1"));

        // Once dbPageTimeout expires, U refreshes to 6 (proving RefreshConflictInvalidatedPages bumped the external epoch).
        dbReader.Session.AdvanceDiskRefreshClockForTest(5000);
        Assert.Equal(6, ReadSingleInt32(dbReader, "SELECT N FROM U WHERE ID = 1"));

        Ok(Method(dbReader, "Close"));
    }
}
