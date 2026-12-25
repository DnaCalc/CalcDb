using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Storage.Windows;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 185 Track 1 multi-user and cross-process locking regression tests replaying sealed ACE 16 records in
/// <c>evidence/r-lock-3-4-txn/</c> and <c>evidence/r-fix-cat-txn/</c>:
/// <list type="bullet">
/// <item><c>evidence/r-lock-3-4-txn/write-timing-optimistic-seechanges</c> (<c>234b7b14d3.a1</c> calls 7-23, b:6-b:40):
/// <c>OpenRecordset("SELECT ...", dbOpenDynaset, dbSeeChanges, dbOptimistic)</c> admission and optimistic cross-process
/// <c>Update</c> preserving concurrent same-page updates and inserts.</item>
/// <item><c>evidence/r-lock-3-4-txn/write-original-unconflicting</c> (<c>6ac30defa1.a1</c> calls 15-74) and
/// <c>evidence/r-lock-3-4-txn/write-original-same-row</c>: optimistic <c>3197</c> conflict detection on external
/// same-row change, retry overwrite, and external OS <c>3260</c> lock refusal keeping <c>EditMode = 1</c>.</item>
/// <item><c>evidence/r-lock-3-4-txn/write-ddl-vs-open-transaction</c> (<c>bc9e5dc345.a1</c> calls 8-25, b:6-b:51) and
/// <c>evidence/r-fix-cat-txn/write-ddl-vs-open-transaction-ddl-first</c> (<c>b883d321ff.a1</c>, peer-DDL <c>3262</c>
/// and post-rollback release; peer <c>SELECT</c> <c>3261</c> stays Open): uncommitted DML table holds refusing
/// same-transaction DDL with <c>3211</c> and peer DDL with <c>3262</c> while admitting peer <c>SELECT</c> and
/// post-<c>Rollback</c> DDL, plus DDL-first exclusive lock retention across the transaction.</item>
/// <item><c>evidence/r-lock-3-4-txn/txn-local-xproc-far-row</c> (<c>e904f2552d.a1</c> calls 18-38, b:18-b:41):
/// PK-targeted <c>UPDATE</c> avoiding far-page cache pollution so uncached far pages load fresh while cached pages
/// stay stale within <c>dbPageTimeout</c>.</item>
/// <item><c>evidence/r-lock-3-4-txn/txn-flush-live-images</c> (<c>a18d9be044.a1</c>),
/// <c>evidence/r-lock-3-4-txn/txn-local-xproc-same-page-mdb</c> (<c>f664ab69e5.a1</c>),
/// <c>evidence/r-lock-3-4-txn/txn-multi-two-files</c> (<c>ad5b7e5587.a1</c>), and
/// <c>evidence/r-lock-3-4-txn/read-role-edit-existing-readers</c> (<c>4700265460.a1</c>): lock-file slot reuse,
/// last-close <c>.laccdb</c>/<c>.ldb</c> cleanup, and concurrent reader coexistence during pessimistic edit/update.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave185MultiUserLockingTests : ComManagedTestBase
{
    private const string RLock34TxnMainAccdbSha = "d13aa3a9aa41e0498f91377b1d936ddef59367392f9827944b37c17c0a7a6a44";
    private const string RLock34TxnMainMdbSha = "ea5a85d97d5e9b2690100863d6786ac1e43dbc91af7431dd8825b94f621ea490";
    private const string RLock34TxnSecondAccdbSha = "18c9562d14846b53ce9ba204b6bd2ed4b2bfb564fb43910f624d6135ced93847";

    [Fact]
    public void Write_timing_optimistic_seechanges_admits_select_dynaset_and_preserves_peer_same_page_and_insert_writes()
    {
        // evidence/r-lock-3-4-txn/write-timing-optimistic-seechanges (234b7b14d3.a1 calls 7-23, b:6-b:40):
        string path = CopyFixture(RLock34TxnMainAccdbSha, "w185-seechanges.accdb");

        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DatabaseObject dbA = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);

        // Call 7: SELECT dynaset (2) with dbSeeChanges (512) and dbOptimistic (3) is admitted.
        DispatchObject ra = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "SELECT * FROM T WHERE ID = 1", 2, 512, 3)));
        DispatchObject afl = Recover<DispatchObject>(Ok(Get(ra, "Fields")));
        DispatchObject aN = Item(afl, "N");

        // Unrecorded neighbours remain refused by name.
        AssertNotModelled(Method(dbA, "OpenRecordset", "SELECT * FROM T WHERE ID = 1", 2, 512, 2), "NotModelled.OpenRecordsetQueryLockEdit");
        AssertNotModelled(Method(dbA, "OpenRecordset", "SELECT * FROM T WHERE ID = 1", 2, 512, 4), "NotModelled.OpenRecordsetQueryLockEdit");

        // Calls 10-12: Edit, assign N = 9002, EditMode = 1.
        Ok(Method(ra, "Edit"));
        Ok(Put(aN, "Value", 9002));
        Assert.Equal((short)1, Int16Value(Ok(Get(ra, "EditMode"))));

        // Participant b (external OS writes): updates same-page row 2 (V+1 and N=8002), far row 64 (V+1),
        // table U row 1 (N+1), and inserts row 200 into T while a holds optimistic Edit on row 1.
        string pad200 = new('x', 200);
        CommitExternalOsSql(
            path,
            "UPDATE T SET V = V + 1 WHERE ID = 2",
            "UPDATE T SET V = V + 1 WHERE ID = 64",
            "UPDATE U SET N = N + 1 WHERE ID = 1",
            $"INSERT INTO T (ID, N, V, S) VALUES (200, 2000, 0, '{pad200}')",
            "UPDATE T SET N = 8002 WHERE ID = 2");

        // Call 15-21: a's optimistic Update succeeds without clobbering b's same-page or index/TDEF writes.
        Ok(Method(ra, "Update"));
        Assert.Equal((short)0, Int16Value(Ok(Get(ra, "EditMode"))));
        Assert.Equal(9002, Int32Value(Ok(Get(aN, "Value"))));

        Ok(Method(ra, "Close"));
        Ok(Method(dbA, "Close"));

        // Fresh reader verifies every row from both participants survived intact.
        DBEngineObject engCheck = CreateDaoEngine(fresh: true);
        DatabaseObject dbCheck = OpenDaoPath(path, exclusive: false, readOnly: true, engine: engCheck);
        Assert.Equal([(1, 9002, 0), (2, 8002, 1), (64, 640, 1), (200, 2000, 0)], ReadIdNVRows(dbCheck, "SELECT ID, N, V FROM T WHERE ID IN (1, 2, 64, 200) ORDER BY ID"));
        Assert.Equal(2, ReadSingleInt32(dbCheck, "SELECT N FROM U WHERE ID = 1"));
        Ok(Method(dbCheck, "Close"));

        // Jet 4 MDB (2, 512, 3) is admitted identically to ACCDB (evidence/r-q99-ready-gate/lock-xproc-pessimistic-seechanges-ddl-accdb-mdb
        // b54d52d4a0.a1 calls 121-150), while unrecorded MDB LockEdit neighbours (2, 512, 2) and (2, 512, 4) stay refused by name.
        string mdbPath = CopyFixture(RLock34TxnMainMdbSha, "w185-seechanges.mdb");
        DBEngineObject engMdb = CreateDaoEngine(fresh: true);
        DatabaseObject dbMdb = OpenDaoPath(mdbPath, exclusive: false, readOnly: false, engine: engMdb);
        DispatchObject raMdb = Recover<DispatchObject>(Ok(Method(dbMdb, "OpenRecordset", "SELECT * FROM T WHERE ID = 1", 2, 512, 3)));
        Ok(Method(raMdb, "Close"));
        AssertNotModelled(Method(dbMdb, "OpenRecordset", "SELECT * FROM T WHERE ID = 1", 2, 512, 2), "NotModelled.OpenRecordsetQueryLockEdit");
        AssertNotModelled(Method(dbMdb, "OpenRecordset", "SELECT * FROM T WHERE ID = 1", 2, 512, 4), "NotModelled.OpenRecordsetQueryLockEdit");
        Ok(Method(dbMdb, "Close"));
    }

    [Fact]
    public void Optimistic_update_detects_external_same_row_3197_and_external_os_page_lock_3260()
    {
        // evidence/r-lock-3-4-txn/write-original-unconflicting (6ac30defa1.a1 calls 15-74) and
        // cross-process optimistic Update against an active external OS page lock (DAO 3260, EditMode kept at 1):
        string path = CopyFixture(RLock34TxnMainAccdbSha, "w185-optimistic-conflicts.accdb");

        DBEngineObject engA = CreateDaoEngine(fresh: true);
        Ok(Method(engA, "SetOption", 57, 1));
        Ok(Method(engA, "SetOption", 63, 5));
        DatabaseObject dbA = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);

        // Phase 1: b modifies unconflicting column V of the SAME row 1 while a edits N = 100 -> first Update 3197, second overwrites.
        DispatchObject ra = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "SELECT * FROM T WHERE ID = 1", 2, 0, 3)));
        DispatchObject aN = Item(Recover<DispatchObject>(Ok(Get(ra, "Fields"))), "N");
        Ok(Method(ra, "Edit"));
        Ok(Put(aN, "Value", 100));
        Assert.Equal((short)1, Int16Value(Ok(Get(ra, "EditMode"))));

        CommitExternalOsSql(path, "UPDATE T SET V = 77 WHERE ID = 1");

        Failure conflict = Fail(Method(ra, "Update"));
        Assert.Equal(FailureKind.Dao, conflict.Kind);
        Assert.Equal(3197, conflict.Number);
        Assert.Equal((short)1, Int16Value(Ok(Get(ra, "EditMode"))));

        Ok(Method(ra, "Update"));
        Assert.Equal((short)0, Int16Value(Ok(Get(ra, "EditMode"))));
        Ok(Method(ra, "Move", 0));
        Failure noEdit = Fail(Method(ra, "CancelUpdate"));
        Assert.Equal(3020, noEdit.Number);

        // Phase 2: peer holds an active OS page lock on row 2 (same page as row 1) -> a's optimistic Update fails 3260
        // twice keeping EditMode = 1, Move(0) clears EditMode = 0, CancelUpdate fails 3020.
        DBEngineObject engB = CreateDaoEngine(fresh: true);
        DatabaseObject dbB = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);
        DispatchObject wsB = Item(Recover<DispatchObject>(Ok(Get(engB, "Workspaces"))), 0);

        Ok(Method(ra, "Edit"));
        Ok(Put(aN, "Value", 101));
        Assert.Equal((short)1, Int16Value(Ok(Get(ra, "EditMode"))));

        Ok(Method(wsB, "BeginTrans"));
        Ok(Method(dbB, "Execute", "UPDATE T SET N = 25, V = 78 WHERE ID = 2", 128));

        Failure locked1 = Fail(Method(ra, "Update"));
        Assert.Equal(FailureKind.Dao, locked1.Kind);
        Assert.Equal(3260, locked1.Number);
        Assert.Contains("currently locked by user", locked1.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Equal((short)1, Int16Value(Ok(Get(ra, "EditMode"))));

        Failure locked2 = Fail(Method(ra, "Update"));
        Assert.Equal(3260, locked2.Number);
        Assert.Equal((short)1, Int16Value(Ok(Get(ra, "EditMode"))));

        Ok(Method(ra, "Move", 0));
        Assert.Equal((short)0, Int16Value(Ok(Get(ra, "EditMode"))));
        Assert.Equal(3020, Fail(Method(ra, "CancelUpdate")).Number);

        // Also verify local-table dynaset RecordsetObject optimistic Update against the same OS page lock fails 3260.
        DispatchObject rt = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "T", 2, 0, 3)));
        DispatchObject tN = Item(Recover<DispatchObject>(Ok(Get(rt, "Fields"))), "N");
        Ok(Method(rt, "Edit"));
        Ok(Put(tN, "Value", 102));
        Failure tableLocked = Fail(Method(rt, "Update"));
        Assert.Equal(FailureKind.Dao, tableLocked.Kind);
        Assert.Equal(3260, tableLocked.Number);
        Assert.Equal((short)1, Int16Value(Ok(Get(rt, "EditMode"))));
        Ok(Method(rt, "CancelUpdate"));
        Ok(Method(rt, "Close"));

        Ok(Method(wsB, "CommitTrans"));
        Ok(Method(dbB, "Close"));
        Ok(Method(ra, "Close"));
        Ok(Method(dbA, "Close"));

        // Verify Phase 1 overwrite (N=100, V=0) and Phase 2 peer commit (row 2 N=25, V=78).
        DBEngineObject engCheck = CreateDaoEngine(fresh: true);
        DatabaseObject dbCheck = OpenDaoPath(path, exclusive: false, readOnly: true, engine: engCheck);
        Assert.Equal([(1, 100, 0), (2, 25, 78)], ReadIdNVRows(dbCheck, "SELECT ID, N, V FROM T WHERE ID IN (1, 2) ORDER BY ID"));
        Ok(Method(dbCheck, "Close"));
    }

    [Fact]
    public void Write_ddl_vs_open_transaction_refuses_same_txn_3211_and_peer_3262_then_admits_after_rollback()
    {
        // evidence/r-lock-3-4-txn/write-ddl-vs-open-transaction (bc9e5dc345.a1 calls 8-25, b:6-b:51):
        string path = CopyFixture(RLock34TxnMainAccdbSha, "w185-ddl-vs-txn.accdb");

        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DatabaseObject dbA = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);
        DispatchObject wsA = Item(Recover<DispatchObject>(Ok(Get(engA, "Workspaces"))), 0);

        DBEngineObject engB = CreateDaoEngine(fresh: true);
        Ok(Method(engB, "SetOption", 57, 1));
        Ok(Method(engB, "SetOption", 63, 5));
        DatabaseObject dbB = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);

        // a: BeginTrans + INSERT INTO U -> holds DML table lock on U.
        Ok(Method(wsA, "BeginTrans"));
        Ok(Method(dbA, "Execute", "INSERT INTO U (ID, N, W) VALUES (10, 10, 'in-txn')", 128));
        Assert.Equal(1, Int32Value(Ok(Get(dbA, "RecordsAffected"))));

        // Calls 13, 18: same-transaction DDL on U after uncommitted DML fails DAO 3211 (RecordsAffected = 0).
        Failure alterA = Fail(Method(dbA, "Execute", "ALTER TABLE U ADD COLUMN Za LONG", 128));
        Assert.Equal(FailureKind.Dao, alterA.Kind);
        Assert.Equal(3211, alterA.Number);
        Assert.Equal(0, Int32Value(Ok(Get(dbA, "RecordsAffected"))));

        Failure indexA = Fail(Method(dbA, "Execute", "CREATE INDEX IX_Ua ON U (N)", 128));
        Assert.Equal(FailureKind.Dao, indexA.Kind);
        Assert.Equal(3211, indexA.Number);
        Assert.Equal(0, Int32Value(Ok(Get(dbA, "RecordsAffected"))));

        // Calls b:6, b:11, b:16: peer DDL on U fails DAO 3262 while a's transaction holds U.
        Failure alterB = Fail(Method(dbB, "Execute", "ALTER TABLE U ADD COLUMN Zb LONG", 128));
        Assert.Equal(FailureKind.Dao, alterB.Kind);
        Assert.Equal(3262, alterB.Number);
        Assert.Contains("Could not lock table 'U'", alterB.Description, StringComparison.Ordinal);
        Assert.Equal(0, Int32Value(Ok(Get(dbB, "RecordsAffected"))));

        Failure indexB = Fail(Method(dbB, "Execute", "CREATE INDEX IX_Ub ON U (W)", 128));
        Assert.Equal(FailureKind.Dao, indexB.Kind);
        Assert.Equal(3262, indexB.Number);
        Assert.Equal(0, Int32Value(Ok(Get(dbB, "RecordsAffected"))));

        Failure dropB = Fail(Method(dbB, "Execute", "DROP TABLE U", 128));
        Assert.Equal(FailureKind.Dao, dropB.Kind);
        Assert.Equal(3262, dropB.Number);
        Assert.Equal(0, Int32Value(Ok(Get(dbB, "RecordsAffected"))));

        // Call b:31: peer SELECT on U still succeeds and reads only the 4 committed rows.
        Assert.Equal(4, ReadSingleInt32(dbB, "SELECT COUNT(*) FROM U"));

        // Call 25: a rolls back, releasing its DML hold and OS table-open lock on U.
        Ok(Method(wsA, "Rollback"));

        // Call b:51: peer ALTER TABLE U ADD COLUMN Zc LONG now succeeds.
        Ok(Method(dbB, "Execute", "ALTER TABLE U ADD COLUMN Zc LONG", 128));
        Assert.Equal(0, Int32Value(Ok(Get(dbB, "RecordsAffected"))));

        Ok(Method(dbB, "Close"));
        Ok(Method(dbA, "Close"));

        // Verify DDL-first inside BeginTrans (evidence/r-fix-cat-txn/write-ddl-vs-open-transaction-ddl-first b883d321ff.a1,
        // peer-DDL 3262 + post-rollback release; peer SELECT 3261 stays Open):
        // ALTER TABLE -> INSERT INTO U -> OpenRecordset("U", 2) + Close -> Rollback + Close leaves zero leaked
        // SameThreadOsLockTracker entries.
        string ddlFirstPath = CopyFixture(RLock34TxnMainAccdbSha, "w185-ddl-first-vs-txn.accdb");
        DBEngineObject engD1 = CreateDaoEngine(fresh: true);
        DatabaseObject dbD1 = OpenDaoPath(ddlFirstPath, exclusive: false, readOnly: false, engine: engD1);
        DispatchObject wsD1 = Item(Recover<DispatchObject>(Ok(Get(engD1, "Workspaces"))), 0);
        DBEngineObject engD2 = CreateDaoEngine(fresh: true);
        Ok(Method(engD2, "SetOption", 57, 1));
        Ok(Method(engD2, "SetOption", 63, 5));
        DatabaseObject dbD2 = OpenDaoPath(ddlFirstPath, exclusive: false, readOnly: false, engine: engD2);

        Ok(Method(wsD1, "BeginTrans"));
        Ok(Method(dbD1, "Execute", "ALTER TABLE U ADD COLUMN Za LONG", 128));
        Ok(Method(dbD1, "Execute", "INSERT INTO U (ID, N, W) VALUES (10, 10, 'in-txn')", 128));
        DispatchObject rsD1 = Recover<DispatchObject>(Ok(Method(dbD1, "OpenRecordset", "U", 2)));
        Ok(Method(rsD1, "Close"));

        Assert.Equal(3262, Fail(Method(dbD2, "Execute", "ALTER TABLE U ADD COLUMN Zb LONG", 128)).Number);
        Assert.Equal(3262, Fail(Method(dbD2, "Execute", "CREATE INDEX IX_Ub ON U (W)", 128)).Number);
        Assert.Equal(3262, Fail(Method(dbD2, "Execute", "DROP TABLE U", 128)).Number);

        Ok(Method(wsD1, "Rollback"));
        Ok(Method(dbD2, "Execute", "ALTER TABLE U ADD COLUMN Zc LONG", 128));

        Ok(Method(dbD2, "Close"));
        Ok(Method(dbD1, "Close"));
        Assert.Equal(0, ComDatabaseSession.ActiveSameThreadLockCountForTest(ddlFirstPath));
    }

    [Fact]
    public void Txn_local_xproc_far_row_reads_uncached_far_page_fresh_and_keeps_cached_pages_stale_within_timeout()
    {
        // evidence/r-lock-3-4-txn/txn-local-xproc-far-row (e904f2552d.a1 calls 18-38, b:18-b:41):
        string path = CopyFixture(RLock34TxnMainAccdbSha, "w185-far-row.accdb");

        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DatabaseObject dbA = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);
        DispatchObject wsA = Item(Recover<DispatchObject>(Ok(Get(engA, "Workspaces"))), 0);

        DBEngineObject engB = CreateDaoEngine(fresh: true);
        DatabaseObject dbB = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);
        DispatchObject wsB = Item(Recover<DispatchObject>(Ok(Get(engB, "Workspaces"))), 0);

        // Phase 1: a updates row 1 (ID=1, page 1) inside txn; b updates far row 64 (ID=64) & commits; then a commits.
        Ok(Method(wsA, "BeginTrans"));
        Ok(Method(dbA, "Execute", "UPDATE T SET N = N + 1000 WHERE ID = 1", 128));

        Ok(Method(wsB, "BeginTrans"));
        Ok(Method(dbB, "Execute", "UPDATE T SET V = V + 5 WHERE ID = 64", 128));
        Ok(Method(wsB, "CommitTrans"));

        Ok(Method(wsA, "CommitTrans"));

        // b read page 1 during its forward scan to row 64 -> keeps row 1 stale at 10 while seeing its own row 64 V = 5.
        Assert.Equal([(1, 10, 0), (2, 20, 0), (64, 640, 5)], ReadIdNVRows(dbB, "SELECT ID, N, V FROM T WHERE ID IN (1, 2, 64) ORDER BY ID"));
        // a stopped on page 1 during UPDATE WHERE ID = 1 -> row 64's page was never cached -> loads V = 5 fresh (call 19[2].1[2].0).
        Assert.Equal([(1, 1010, 0), (2, 20, 0), (64, 640, 5)], ReadIdNVRows(dbA, "SELECT ID, N, V FROM T WHERE ID IN (1, 2, 64) ORDER BY ID"));

        // Phase 2: a updates row 1 inside txn; b updates far row 64 (V = 10) & commits; a rolls back.
        Ok(Method(wsA, "BeginTrans"));
        Ok(Method(dbA, "Execute", "UPDATE T SET N = N + 1000 WHERE ID = 1", 128));

        Ok(Method(wsB, "BeginTrans"));
        Ok(Method(dbB, "Execute", "UPDATE T SET V = V + 5 WHERE ID = 64", 128));
        Ok(Method(wsB, "CommitTrans"));

        Ok(Method(wsA, "Rollback"));

        // Both keep unrelated cached pages stale within dbPageTimeout: b still sees row 1 N=10 & row 64 V=10;
        // a still sees row 1 N=1010 & row 64 V=5 (call 38[2].1[2].0).
        Assert.Equal([(1, 10, 0), (2, 20, 0), (64, 640, 10)], ReadIdNVRows(dbB, "SELECT ID, N, V FROM T WHERE ID IN (1, 2, 64) ORDER BY ID"));
        Assert.Equal([(1, 1010, 0), (2, 20, 0), (64, 640, 5)], ReadIdNVRows(dbA, "SELECT ID, N, V FROM T WHERE ID IN (1, 2, 64) ORDER BY ID"));

        // After DBEngine.Idle(8), both converge to committed (1010, 0) / (640, 10).
        Ok(Method(engA, "Idle", 8));
        Ok(Method(engB, "Idle", 8));
        Assert.Equal([(1, 1010, 0), (2, 20, 0), (64, 640, 10)], ReadIdNVRows(dbA, "SELECT ID, N, V FROM T WHERE ID IN (1, 2, 64) ORDER BY ID"));
        Assert.Equal([(1, 1010, 0), (2, 20, 0), (64, 640, 10)], ReadIdNVRows(dbB, "SELECT ID, N, V FROM T WHERE ID IN (1, 2, 64) ORDER BY ID"));

        Ok(Method(dbB, "Close"));
        Ok(Method(dbA, "Close"));

        // Also exercise the uncoordinated external OS write path (bypassing InProcessFileCoordinator) for both phases
        // of evidence/r-lock-3-4-txn/txn-local-xproc-far-row (e904f2552d.a1 calls 18-38).
        string extPath = CopyFixture(RLock34TxnMainAccdbSha, "w185-far-row-ext.accdb");
        DBEngineObject engExtA = CreateDaoEngine(fresh: true);
        DatabaseObject dbExtA = OpenDaoPath(extPath, exclusive: false, readOnly: false, engine: engExtA);
        DispatchObject wsExtA = Item(Recover<DispatchObject>(Ok(Get(engExtA, "Workspaces"))), 0);

        Ok(Method(wsExtA, "BeginTrans"));
        Ok(Method(dbExtA, "Execute", "UPDATE T SET N = N + 1000 WHERE ID = 1", 128));
        CommitExternalOsSql(extPath, "UPDATE T SET V = V + 5 WHERE ID = 64");
        Ok(Method(wsExtA, "CommitTrans"));

        Assert.Equal([(1, 1010, 0), (2, 20, 0), (64, 640, 5)], ReadIdNVRows(dbExtA, "SELECT ID, N, V FROM T WHERE ID IN (1, 2, 64) ORDER BY ID"));

        Ok(Method(wsExtA, "BeginTrans"));
        Ok(Method(dbExtA, "Execute", "UPDATE T SET N = N + 1000 WHERE ID = 1", 128));
        CommitExternalOsSql(extPath, "UPDATE T SET V = V + 5 WHERE ID = 64");
        Ok(Method(wsExtA, "Rollback"));

        Assert.Equal([(1, 1010, 0), (2, 20, 0), (64, 640, 5)], ReadIdNVRows(dbExtA, "SELECT ID, N, V FROM T WHERE ID IN (1, 2, 64) ORDER BY ID"));
        Ok(Method(engExtA, "Idle", 8));
        Assert.Equal([(1, 1010, 0), (2, 20, 0), (64, 640, 10)], ReadIdNVRows(dbExtA, "SELECT ID, N, V FROM T WHERE ID IN (1, 2, 64) ORDER BY ID"));
        Ok(Method(dbExtA, "Close"));
    }

    [Fact]
    public void Pk_equality_update_with_held_snapshot_view_does_not_corrupt_read_view_on_success_or_failure()
    {
        // Regression for PageCache.EvictUnpinnedCleanFramesIfNoActiveViews: an active snapshot ReadView
        // must remain readable (including far page 64) across both succeeding and failing PK-equality UPDATEs.
        string path = CopyFixture(RLock34TxnMainAccdbSha, "w185-pk-update-held-view.accdb");

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);

        // Hold an active dbOpenSnapshot on T (registers a PageCache ReadView) before touching far row 64.
        DispatchObject snap = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, N, V FROM T WHERE ID IN (1, 2, 64) ORDER BY ID", DbOpenSnapshot)));

        // Succeeding PK-equality UPDATE on row 1.
        Ok(Method(db, "Execute", "UPDATE T SET V = V + 1 WHERE ID = 1", 128));

        // Failing PK-equality UPDATE on row 1 (duplicate PK -> DAO 3022).
        Failure dupPk = Fail(Method(db, "Execute", "UPDATE T SET ID = 2 WHERE ID = 1", 128));
        Assert.Equal(FailureKind.Dao, dupPk.Kind);
        Assert.Equal(3022, dupPk.Number);

        // Read all rows (including far row 64) from the held snapshot without PinFailureKind.NoSource.
        var rows = new List<(int Id, int N, int V)>();
        while (!BoolValue(Ok(Get(snap, "EOF"))))
        {
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(snap, "Fields")));
            rows.Add((
                Int32Value(Ok(Get(Item(flds, 0), "Value"))),
                Int32Value(Ok(Get(Item(flds, 1), "Value"))),
                Int32Value(Ok(Get(Item(flds, 2), "Value")))));
            Ok(Method(snap, "MoveNext"));
        }
        Assert.Equal([(1, 10, 0), (2, 20, 0), (64, 640, 0)], rows);

        Ok(Method(snap, "Close"));
        Ok(Method(db, "Close"));
    }

    [Fact]
    public void Lockfile_slot_reuse_and_last_close_deletion_across_accdb_mdb_and_two_files()
    {
        // 1. ACCDB single-slot size (64 B), dual-session growth (128 B), slot reuse, and last-close deletion
        //    (evidence/r-lock-3-4-txn/txn-flush-live-images a18d9be044.a1).
        string accdbPath = CopyFixture(RLock34TxnMainAccdbSha, "w185-slot-reuse.accdb");
        string laccdbPath = LockFile.PathFor(accdbPath);

        DBEngineObject eng1 = CreateDaoEngine(fresh: true);
        DatabaseObject db1 = OpenDaoPath(accdbPath, exclusive: false, readOnly: false, engine: eng1);
        Assert.True(File.Exists(laccdbPath));
        Assert.Equal(64L, new FileInfo(laccdbPath).Length);

        DBEngineObject eng2 = CreateDaoEngine(fresh: true);
        DatabaseObject db2 = OpenDaoPath(accdbPath, exclusive: false, readOnly: false, engine: eng2);
        Assert.Equal(128L, new FileInfo(laccdbPath).Length);

        Ok(Method(db2, "Close"));
        Assert.True(File.Exists(laccdbPath));
        Ok(Method(db1, "Close"));
        Assert.False(File.Exists(laccdbPath));

        // Reopen after full close reuses slot 1 (64 B).
        DBEngineObject eng3 = CreateDaoEngine(fresh: true);
        DatabaseObject db3 = OpenDaoPath(accdbPath, exclusive: false, readOnly: false, engine: eng3);
        Assert.Equal(64L, new FileInfo(laccdbPath).Length);
        Ok(Method(db3, "Close"));
        Assert.False(File.Exists(laccdbPath));

        // 2. Jet 4 MDB same-page 3260 conflict + clean .ldb deletion on last close in both close orders
        //    (evidence/r-lock-3-4-txn/txn-local-xproc-same-page-mdb f664ab69e5.a1).
        string mdbPath = CopyFixture(RLock34TxnMainMdbSha, "w185-same-page.mdb");
        string ldbPath = LockFile.PathFor(mdbPath);
        DBEngineObject engMa = CreateDaoEngine(fresh: true);
        DatabaseObject dbMa = OpenDaoPath(mdbPath, exclusive: false, readOnly: false, engine: engMa);
        DispatchObject wsMa = Item(Recover<DispatchObject>(Ok(Get(engMa, "Workspaces"))), 0);

        DBEngineObject engMb = CreateDaoEngine(fresh: true);
        Ok(Method(engMb, "SetOption", 57, 1));
        Ok(Method(engMb, "SetOption", 63, 5));
        DatabaseObject dbMb = OpenDaoPath(mdbPath, exclusive: false, readOnly: false, engine: engMb);
        DispatchObject wsMb = Item(Recover<DispatchObject>(Ok(Get(engMb, "Workspaces"))), 0);

        Assert.True(File.Exists(ldbPath));
        Assert.Equal(128L, new FileInfo(ldbPath).Length);

        Ok(Method(wsMa, "BeginTrans"));
        Ok(Method(dbMa, "Execute", "UPDATE T SET N = N + 1000 WHERE ID = 1", 128));
        Ok(Method(wsMb, "BeginTrans"));
        Assert.Equal(3260, Fail(Method(dbMb, "Execute", "UPDATE T SET V = V + 5 WHERE ID = 2", 128)).Number);
        Ok(Method(wsMa, "CommitTrans"));
        Ok(Method(wsMb, "CommitTrans"));

        Ok(Method(dbMa, "Close"));
        Assert.True(File.Exists(ldbPath));
        Ok(Method(dbMb, "Close"));
        Assert.False(File.Exists(ldbPath));

        // 3. Two-file transaction commit/rollback + clean deletion of both .laccdb files on last close
        //    (evidence/r-lock-3-4-txn/txn-multi-two-files ad5b7e5587.a1).
        string mainPath = CopyFixture(RLock34TxnMainAccdbSha, "w185-multi-main.accdb");
        string secondPath = CopyFixture(RLock34TxnSecondAccdbSha, "w185-multi-second.accdb");
        string mainLock = LockFile.PathFor(mainPath);
        string secondLock = LockFile.PathFor(secondPath);

        DBEngineObject engTa = CreateDaoEngine(fresh: true);
        DatabaseObject dbTa1 = OpenDaoPath(mainPath, exclusive: false, readOnly: false, engine: engTa);
        DatabaseObject dbTa2 = OpenDaoPath(secondPath, exclusive: false, readOnly: false, engine: engTa);
        DispatchObject wsTa = Item(Recover<DispatchObject>(Ok(Get(engTa, "Workspaces"))), 0);

        DBEngineObject engTb = CreateDaoEngine(fresh: true);
        DatabaseObject dbTb1 = OpenDaoPath(mainPath, exclusive: false, readOnly: false, engine: engTb);
        DatabaseObject dbTb2 = OpenDaoPath(secondPath, exclusive: false, readOnly: false, engine: engTb);

        Ok(Method(wsTa, "BeginTrans"));
        Ok(Method(dbTa1, "Execute", "UPDATE T SET N = N + 1000 WHERE ID = 1", 128));
        Ok(Method(dbTa2, "Execute", "UPDATE T2 SET N = N + 1000 WHERE ID = 1", 128));
        Ok(Method(wsTa, "CommitTrans"));

        Ok(Method(wsTa, "BeginTrans"));
        Ok(Method(dbTa2, "Execute", "UPDATE T2 SET N = N + 1000 WHERE ID = 2", 128));
        Ok(Method(dbTa1, "Execute", "UPDATE T SET N = N + 1000 WHERE ID = 2", 128));
        Ok(Method(wsTa, "Rollback"));

        Ok(Method(dbTb2, "Close"));
        Ok(Method(dbTb1, "Close"));
        Assert.True(File.Exists(mainLock));
        Assert.True(File.Exists(secondLock));

        Ok(Method(dbTa2, "Close"));
        Ok(Method(dbTa1, "Close"));
        Assert.False(File.Exists(mainLock));
        Assert.False(File.Exists(secondLock));
    }

    [Fact]
    public void Read_role_existing_readers_coexist_with_pessimistic_edit_and_update()
    {
        // evidence/r-lock-3-4-txn/read-role-edit-existing-readers (4700265460.a1 calls 8-24, b:5-b:153):
        string path = CopyFixture(RLock34TxnMainAccdbSha, "w185-read-role.accdb");

        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DatabaseObject dbA = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);

        DBEngineObject engB = CreateDaoEngine(fresh: true);
        DatabaseObject dbB = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);

        // b opens all 4 reader cursor kinds before a starts Edit.
        DispatchObject hs = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT ID, N, V FROM T WHERE ID IN (1, 2, 64) ORDER BY ID", 4)));
        DispatchObject hd = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT ID, N, V FROM T WHERE ID IN (1, 2, 64) ORDER BY ID", 2)));
        DispatchObject hf = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT ID, N, V FROM T WHERE ID IN (1, 2, 64) ORDER BY ID", 8)));
        DispatchObject ht = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "T", 1)));
        Ok(Put(ht, "Index", "PK_T"));
        Ok(Method(ht, "MoveFirst"));

        // a opens pessimistic dynaset on row 1 and enters Edit.
        DispatchObject ra = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "SELECT * FROM T WHERE ID = 1", 2, 0, 2)));
        DispatchObject aN = Item(Recover<DispatchObject>(Ok(Get(ra, "Fields"))), "N");
        Ok(Method(ra, "Edit"));
        Assert.Equal((short)1, Int16Value(Ok(Get(ra, "EditMode"))));

        // While a holds pessimistic Edit, all 4 held readers Move(0) cleanly and read original N = 10.
        foreach (DispatchObject reader in new[] { hs, hd, hf, ht })
        {
            Ok(Method(reader, "Move", 0));
            Assert.Equal(10, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(reader, "Fields"))), "N"), "Value"))));
        }

        // a assigns N = 5555 and commits Update.
        Ok(Put(aN, "Value", 5555));
        Ok(Method(ra, "Update"));

        // b calls Requery on hs, hd, hf (all succeed) and ht (table-type fails 3251).
        Ok(Method(hs, "Requery"));
        Ok(Method(hd, "Requery"));
        Ok(Method(hf, "Requery"));
        Assert.Equal(3251, Fail(Method(ht, "Requery")).Number);

        Ok(Method(hs, "Close"));
        Ok(Method(hd, "Close"));
        Ok(Method(hf, "Close"));
        Ok(Method(ht, "Close"));
        Ok(Method(dbB, "Close"));
        Ok(Method(ra, "Close"));
        Ok(Method(dbA, "Close"));

        // Fresh reader verifies row 1 committed as N = 5555.
        DBEngineObject engCheck = CreateDaoEngine(fresh: true);
        DatabaseObject dbCheck = OpenDaoPath(path, exclusive: false, readOnly: true, engine: engCheck);
        Assert.Equal(5555, ReadSingleInt32(dbCheck, "SELECT N FROM T WHERE ID = 1"));
        Ok(Method(dbCheck, "Close"));
    }

    private List<(int Id, int N, int V)> ReadIdNVRows(DatabaseObject db, string sql)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", sql, 4)));
        var rows = new List<(int, int, int)>();
        try
        {
            while (!BoolValue(Ok(Get(rs, "EOF"))))
            {
                DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
                int id = Int32Value(Ok(Get(Item(flds, 0), "Value")));
                int n = Int32Value(Ok(Get(Item(flds, 1), "Value")));
                int v = Int32Value(Ok(Get(Item(flds, 2), "Value")));
                rows.Add((id, n, v));
                Ok(Method(rs, "MoveNext"));
            }
        }
        finally
        {
            Ok(Method(rs, "Close"));
        }
        return rows;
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

    private static void AssertNotModelled(CallResult call, string expectedPrefix)
    {
        Failure failure = Fail(call);
        Assert.Equal(FailureKind.NotModelled, failure.Kind);
        Assert.StartsWith(expectedPrefix, failure.Description, StringComparison.Ordinal);
    }

    private void CommitExternalOsSql(string sharedPath, params string[] statements)
    {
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
}
