using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Values;
using System.Text.Json;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 196 Track 2 COM &amp; Multi-User Locking Wave 7 regression tests replaying sealed ACE 16 records:
/// <list type="number">
/// <item><c>evidence/r-q101-ready-gate/edit-complex-row-delete-accdb</c> (<c>c0d0f99ec8.a1</c> calls 422–455):
/// <c>ComplexChildRecordsetObject.GetRows</c> on MVF child <c>Recordset2</c> (<c>dbComplexText</c> <c>Tags</c> and
/// <c>dbComplexLong</c> <c>Nums</c>) opened from a snapshot parent, attachment child <c>Docs</c> field readback,
/// and named refusals (<c>NotModelled.ComplexChildGetRows</c>) on unrecorded neighbours.</item>
/// <item><c>evidence/r-lock-3-4-txn/read-schema-held-descriptors</c> (<c>f506c177f9.a1</c> calls 55–83):
/// <c>ComDatabaseSession.IsPageTimeoutExpired</c> measuring <c>dbPageTimeout</c> from when a peer write actually
/// occurred rather than from <c>Database</c> open, so &gt; 5 s of idle/blocked cursor hold before a peer's
/// <c>DROP TABLE U</c> + <c>CREATE TABLE U</c> does NOT trigger a premature <c>RefreshFromDisk</c> at
/// <c>TableDefs.Refresh</c> (call 64) and <c>OpenRecordset("SELECT * FROM U", 4)</c> (call 74) fails DAO <c>3011</c>
/// while <c>QueryDefs("QT").SQL</c> stays stale.</item>
/// <item><c>evidence/r-lock-3-4-txn/write-promote-bulk-update</c> (<c>cdad26b040.a1</c> calls a:7–33, b:6–45):
/// bulk <c>UPDATE</c> hitting <c>dbMaxLocksPerFile</c> DAO <c>3035</c> and outermost <c>Workspace.Rollback</c>
/// evicting clean cached frames for the touched/rolled-back pages so peer <c>b</c>'s committed
/// <c>UPDATE T SET V = V + 100 WHERE ID = 64</c> is read fresh (<c>SumV = 100</c>, <c>Cnt = 65</c>) while unrelated
/// table <c>U</c> stays stale until <c>Idle(8)</c>.</item>
/// <item><c>evidence/r-lock-3-4-txn/write-alloc-counter-rollback</c> (<c>e2ab27fc67.a1</c> calls a:7–43, b:6–35):
/// <c>SelectRecordsetObject.Update</c> and <c>RecordsetObject.Update</c> refreshing the target table's pages before
/// <c>EditMode.AddNew</c> insert so peer <c>b</c>'s committed AutoNumber row <c>5</c> is preserved alongside
/// <c>a</c>'s post-rollback row <c>6</c> (<c>(1, "c1"), (2, "c2"), (5, "b-after-rollback"), (6, "a-after-rollback")</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave196ComplexGetRowsAndLockWave7Tests : ComManagedTestBase
{
    private const string RLock34TxnMainAccdbSha = "d13aa3a9aa41e0498f91377b1d936ddef59367392f9827944b37c17c0a7a6a44";

    // =========================================================================
    // 1. evidence/r-q101-ready-gate/edit-complex-row-delete-accdb (c0d0f99ec8.a1) calls 422-455
    // =========================================================================

    [Fact]
    public void ComplexChildRecordset_GetRows_replays_r_q101_calls_422_to_455_and_refuses_unrecorded_neighbours()
    {
        // evidence/r-q101-ready-gate/edit-complex-row-delete-accdb (c0d0f99ec8.a1 calls 380-455).
        byte[] beforeDeletes = ExtractEvidenceSnapshot(
            "r-q101-ready-gate",
            "edit-complex-row-delete-accdb",
            "before-deletes");
        string path = TempPath(".accdb");
        File.WriteAllBytes(path, beforeDeletes);

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject dbMut = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        try
        {
            Ok(Method(dbMut, "Execute", "DELETE FROM TMix WHERE ID IN (1, 2, 3, 4, 5)", 0));
        }
        finally
        {
            Ok(Method(dbMut, "Close"));
        }

        // Replay calls 422-455 on a read-only handle with dbOpenSnapshot (4).
        DatabaseObject dbr = OpenDaoPath(path, exclusive: false, readOnly: true, engine: eng);
        try
        {
            DispatchObject qcx = Recover<DispatchObject>(Ok(Method(dbr, "OpenRecordset", "SELECT ID, Tags, Nums, Docs FROM TMix ORDER BY ID", DbOpenSnapshot)));
            try
            {
                DispatchObject qcxf = Recover<DispatchObject>(Ok(Get(qcx, "Fields")));

                // Calls 424-428: Tags (dbComplexText=109) child GetRows(10) -> [0+1, 0+2] ("t6a", "t6b").
                DispatchObject qcxT = Item(qcxf, "Tags");
                DispatchObject qcxTv = Recover<DispatchObject>(Ok(Get(qcxT, "Value")));
                try
                {
                    CallResult tagRows = Ok(Method(qcxTv, "GetRows", 10));
                    try
                    {
                        nint psa = tagRows.Value!.Pointer->Pointer;
                        Assert.Equal(2, GetRowsCount(psa));
                        Assert.Equal("t6a", GetRowsText(psa, 0, 0));
                        Assert.Equal("t6b", GetRowsText(psa, 0, 1));
                    }
                    finally
                    {
                        tagRows.Value?.Dispose();
                    }
                    Assert.True(BoolValue(Ok(Get(qcxTv, "EOF"))));

                    // Negative boundary: GetRows at EOF stays refused by name.
                    AssertNotModelled(Method(qcxTv, "GetRows", 10), "NotModelled.ComplexChildGetRows");

                    // evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb (1e75b79cd3.a1 calls 599-614):
                    // Omitted NumRows defaults to 1 row; 0 and -1 fail DAO 3001; partial GetRows(1) and mid-cursor GetRows succeed;
                    // unrecorded string, > 1_000_000, and ByRef NumRows stay refused by name.
                    Ok(Method(qcxTv, "MoveFirst"));
                    CallResult omittedRow = Ok(Method(qcxTv, "GetRows"));
                    try
                    {
                        nint psa = omittedRow.Value!.Pointer->Pointer;
                        Assert.Equal(1, GetRowsCount(psa));
                        Assert.Equal("t6a", GetRowsText(psa, 0, 0));
                    }
                    finally
                    {
                        omittedRow.Value?.Dispose();
                    }
                    Assert.False(BoolValue(Ok(Get(qcxTv, "EOF"))));

                    Ok(Method(qcxTv, "MoveFirst"));
                    Assert.Equal(3001, Fail(Method(qcxTv, "GetRows", 0)).Number);
                    Ok(Method(qcxTv, "MoveFirst"));
                    Assert.Equal(3001, Fail(Method(qcxTv, "GetRows", -1)).Number);
                    AssertNotModelled(Method(qcxTv, "GetRows", "10"), "NotModelled.ComplexChildGetRows");
                    AssertNotModelled(Method(qcxTv, "GetRows", 1_000_001), "NotModelled.ComplexChildGetRows");

                    CallResult partialRow = Ok(Method(qcxTv, "GetRows", 1));
                    try
                    {
                        nint psa = partialRow.Value!.Pointer->Pointer;
                        Assert.Equal(1, GetRowsCount(psa));
                        Assert.Equal("t6a", GetRowsText(psa, 0, 0));
                    }
                    finally
                    {
                        partialRow.Value?.Dispose();
                    }
                    Assert.False(BoolValue(Ok(Get(qcxTv, "EOF"))));
                    CallResult restRows = Ok(Method(qcxTv, "GetRows", 10));
                    try
                    {
                        nint psa = restRows.Value!.Pointer->Pointer;
                        Assert.Equal(1, GetRowsCount(psa));
                        Assert.Equal("t6b", GetRowsText(psa, 0, 0));
                    }
                    finally
                    {
                        restRows.Value?.Dispose();
                    }
                    Assert.True(BoolValue(Ok(Get(qcxTv, "EOF"))));

                    // Negative boundary: ByRef NumRows stays refused by name (Gate 4 Major #2).
                    Ok(Method(qcxTv, "MoveFirst"));
                    int byRefCount = 10;
                    NativeVariant byRefArg = new() { Vt = (ushort)(VarType.ByRef | VarType.I4), Pointer = (nint)(&byRefCount) };
                    AssertNotModelled(
                        qcxTv.Run(qcxTv.Declaration.Member("GetRows", CalcDb.Com.Declarations.InvokeKind.Method), [(nint)(&byRefArg)]),
                        "NotModelled.ComplexChildGetRows");
                }
                finally
                {
                    Ok(Method(qcxTv, "Close"));
                }

                // Calls 430-434: Nums (dbComplexLong=104) child GetRows(10) -> [0+1, 0+2] (80, 90).
                DispatchObject qcxN = Item(qcxf, "Nums");
                DispatchObject qcxNv = Recover<DispatchObject>(Ok(Get(qcxN, "Value")));
                try
                {
                    CallResult numRows = Ok(Method(qcxNv, "GetRows", 10));
                    try
                    {
                        nint psa = numRows.Value!.Pointer->Pointer;
                        Assert.Equal(2, GetRowsCount(psa));
                        Assert.Equal(80, GetRowsInt32(psa, 0, 0));
                        Assert.Equal(90, GetRowsInt32(psa, 0, 1));
                    }
                    finally
                    {
                        numRows.Value?.Dispose();
                    }
                    Assert.True(BoolValue(Ok(Get(qcxNv, "EOF"))));
                }
                finally
                {
                    Ok(Method(qcxNv, "Close"));
                }

                // Calls 436-450: Docs (dbAttachment=101) field readback + negative boundary on GetRows.
                DispatchObject qcxD = Item(qcxf, "Docs");
                DispatchObject qcxDv = Recover<DispatchObject>(Ok(Get(qcxD, "Value")));
                try
                {
                    DispatchObject qcxDvf = Recover<DispatchObject>(Ok(Get(qcxDv, "Fields")));
                    Assert.Equal("att2.bin", TextValue(Ok(Get(Item(qcxDvf, "FileName"), "Value"))));
                    Assert.Equal("bin", TextValue(Ok(Get(Item(qcxDvf, "FileType"), "Value"))));
                    byte[] expectedFileData = Convert.FromHexString("140000000100000004000000620069006e000000776f726c642d32");
                    Assert.Equal(expectedFileData, ReadByteArray(Ok(Get(Item(qcxDvf, "FileData"), "Value"))));

                    // evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb (1e75b79cd3.a1 calls 620-635):
                    // Attachment child GetRows returns a 6-column [0+6, 0+N] SAFEARRAY.
                    CallResult attRows = Ok(Method(qcxDv, "GetRows", 10));
                    try
                    {
                        nint psa = attRows.Value!.Pointer->Pointer;
                        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
                        Assert.Equal(2, shape.Length);
                        Assert.Equal(6, shape[0].Count);
                        Assert.Equal(1, shape[1].Count);
                        Assert.Equal("att2.bin", GetRowsText(psa, 2, 0));
                        Assert.Equal("bin", GetRowsText(psa, 4, 0));
                    }
                    finally
                    {
                        attRows.Value?.Dispose();
                    }
                }
                finally
                {
                    Ok(Method(qcxDv, "Close"));
                }
            }
            finally
            {
                Ok(Method(qcx, "Close"));
            }
        }
        finally
        {
            Ok(Method(dbr, "Close"));
        }

        // Negative boundary: GetRows on MVF child of an updatable dynaset parent stays refused by name
        // (r-q108 1e75b79cd3.a1 call 573 opened adb read-only, so only non-updatable Snapshot/Dynaset/Table parents are recorded).
        DatabaseObject dbRw = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        try
        {
            DispatchObject dyn = Recover<DispatchObject>(Ok(Method(dbRw, "OpenRecordset", "SELECT ID, Tags FROM TMix ORDER BY ID", DbOpenDynaset)));
            try
            {
                DispatchObject tagsChild = Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(dyn, "Fields"))), "Tags"), "Value")));
                try
                {
                    AssertNotModelled(Method(tagsChild, "GetRows", 10), "NotModelled.ComplexChildGetRows");
                }
                finally
                {
                    Ok(Method(tagsChild, "Close"));
                }
            }
            finally
            {
                Ok(Method(dyn, "Close"));
            }
        }
        finally
        {
            Ok(Method(dbRw, "Close"));
        }
    }

    // =========================================================================
    // 2. r-lock-3-4-txn/read-schema-held-descriptors (f506c177f9.a1) calls 55-83
    // =========================================================================

    [Fact]
    public void Read_schema_held_descriptors_does_not_expire_page_timeout_from_pre_write_idle_wait()
    {
        // evidence/r-lock-3-4-txn/read-schema-held-descriptors (f506c177f9.a1 calls 15-83):
        // Participant a holds ru open while participant b waits > 5 s retrying 3262 DDL (zero disk writes).
        // After a closes ru and b drops+recreates U and updates QT SQL, a calls TableDefs.Refresh() 10 ms later:
        // dbPageTimeout must NOT fire prematurely because b's write is < 5000 ms old, so call 74
        // OpenRecordset("SELECT * FROM U", 4) fails DAO 3011 and QueryDefs("QT").SQL keeps the cached SQL.
        string path = CopyFixture(RLock34TxnMainAccdbSha, "w196-held-descriptors-timeout.accdb");
        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DatabaseObject dbA = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);

        DBEngineObject engB = CreateDaoEngine(fresh: true);
        Ok(Method(engB, "SetOption", 57, 1));
        Ok(Method(engB, "SetOption", 63, 5));
        DatabaseObject dbB = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);

        try
        {
            DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(dbA, "TableDefs")));
            DispatchObject tdfU = Item(tdfs, "U");
            DispatchObject tflU = Recover<DispatchObject>(Ok(Get(tdfU, "Fields")));
            DispatchObject tixU = Recover<DispatchObject>(Ok(Get(tdfU, "Indexes")));
            DispatchObject qdfs = Recover<DispatchObject>(Ok(Get(dbA, "QueryDefs")));
            DispatchObject qdT = Item(qdfs, "QT");
            string initialQtSql = TextValue(Ok(Get(qdT, "SQL")));

            DispatchObject ru = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "SELECT ID, N, W FROM U ORDER BY ID", DbOpenDynaset)));
            DispatchObject rq = Recover<DispatchObject>(Ok(Method(qdT, "OpenRecordset", DbOpenSnapshot)));

            Assert.Equal(3262, Fail(Method(dbB, "Execute", "ALTER TABLE U ADD COLUMN Z1 LONG", 128)).Number);
            Assert.Equal(3262, Fail(Method(dbB, "Execute", "CREATE INDEX IX_U1 ON U (N)", 128)).Number);

            // Simulate the > 5000 ms real-clock wait while b retried 3262 BEFORE any disk write occurred.
            dbA.Session.AdvanceDiskRefreshClockForTest(5500);

            Ok(Method(ru, "Close"));
            Ok(Method(rq, "Close"));

            // Peer b alters, updates QT SQL, drops U, recreates U, and inserts into new U.
            Ok(Method(dbB, "Execute", "ALTER TABLE U ADD COLUMN Z2 LONG", 128));
            Ok(Method(dbB, "Execute", "ALTER TABLE U DROP COLUMN W", 128));
            DispatchObject bqd = Item(Recover<DispatchObject>(Ok(Get(dbB, "QueryDefs"))), "QT");
            Ok(Put(bqd, "SQL", "SELECT ID, N, V FROM T WHERE ID <= 3 ORDER BY ID;"));
            Ok(Method(dbB, "Execute", "DROP TABLE U", 128));
            Ok(Method(dbB, "Execute", "CREATE TABLE U (ID TEXT(10) CONSTRAINT PK_U PRIMARY KEY, Q DOUBLE)", 128));
            Ok(Method(dbB, "Execute", "INSERT INTO U VALUES ('x', 1.5)", 128));

            // Call 64: TableDefs.Refresh() immediately after b's write must NOT prematurely expire dbPageTimeout.
            Assert.False(dbA.Session.IsPageTimeoutExpired(EngineState.DefaultPageTimeoutMs));
            Ok(Method(tdfs, "Refresh"));
            Assert.Equal("U", TextValue(Ok(Get(tdfU, "Name"))));
            Assert.Equal((short)3, Int16Value(Ok(Get(tflU, "Count"))));
            Assert.Equal((short)1, Int16Value(Ok(Get(tixU, "Count"))));

            // Call 74: OpenRecordset("SELECT * FROM U", 4) fails DAO 3011 (0x800A0BC3).
            Failure selectDropped = Fail(Method(dbA, "OpenRecordset", "SELECT * FROM U", DbOpenSnapshot));
            Assert.Equal(FailureKind.Dao, selectDropped.Kind);
            Assert.Equal(3011, selectDropped.Number);
            Assert.Equal(unchecked((int)0x800A0BC3), selectDropped.Scode);

            // Calls 78-83: held qdT still opens and fresh QueryDefs("QT").SQL stays stale before timeout expires.
            DispatchObject rq2 = Recover<DispatchObject>(Ok(Method(qdT, "OpenRecordset", DbOpenSnapshot)));
            Assert.False(BoolValue(Ok(Get(rq2, "EOF"))));
            Ok(Method(rq2, "Close"));
            DispatchObject nqd = Item(Recover<DispatchObject>(Ok(Get(dbA, "QueryDefs"))), "QT");
            Assert.Equal(initialQtSql, TextValue(Ok(Get(nqd, "SQL"))));

            // Once >= 5000 ms actually elapses AFTER b's write, dbPageTimeout expires and TableDefs.Refresh sees new U.
            dbA.Session.AdvanceDiskRefreshClockForTest(5500);
            Assert.True(dbA.Session.IsPageTimeoutExpired(EngineState.DefaultPageTimeoutMs));
            Ok(Method(tdfs, "Refresh"));
            DispatchObject newU = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "SELECT ID, Q FROM U", DbOpenSnapshot)));
            Assert.Equal("x", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(newU, "Fields"))), "ID"), "Value"))));
            Ok(Method(newU, "Close"));
        }
        finally
        {
            Ok(Method(dbB, "Close"));
            Ok(Method(dbA, "Close"));
        }

        // Cross-process OS-write variant (bypasses InProcessFileCoordinator, matching real two-process f506c177f9.a1):
        string xprocPath = CopyFixture(RLock34TxnMainAccdbSha, "w196-held-descriptors-xproc.accdb");
        DBEngineObject engX = CreateDaoEngine(fresh: true);
        DatabaseObject dbX = OpenDaoPath(xprocPath, exclusive: false, readOnly: false, engine: engX);
        try
        {
            DispatchObject tdfsX = Recover<DispatchObject>(Ok(Get(dbX, "TableDefs")));
            DispatchObject tdfUX = Item(tdfsX, "U");
            DispatchObject tflUX = Recover<DispatchObject>(Ok(Get(tdfUX, "Fields")));
            DispatchObject qdTX = Item(Recover<DispatchObject>(Ok(Get(dbX, "QueryDefs"))), "QT");
            string initSqlX = TextValue(Ok(Get(qdTX, "SQL")));

            // > 5000 ms elapses BEFORE peer OS process writes.
            dbX.Session.AdvanceDiskRefreshClockForTest(5500);

            CommitExternalOsSql(
                xprocPath,
                "ALTER TABLE U ADD COLUMN Z2 LONG",
                "ALTER TABLE U DROP COLUMN W",
                "DROP TABLE U",
                "CREATE TABLE U (ID TEXT(10) CONSTRAINT PK_U PRIMARY KEY, Q DOUBLE)",
                "INSERT INTO U VALUES ('x', 1.5)");

            // Peer OS write just occurred: dbPageTimeout must NOT fire prematurely on TableDefs.Refresh()!
            Assert.False(dbX.Session.IsPageTimeoutExpired(EngineState.DefaultPageTimeoutMs));
            Ok(Method(tdfsX, "Refresh"));
            Assert.Equal((short)3, Int16Value(Ok(Get(tflUX, "Count"))));

            // Call 74: OpenRecordset("SELECT * FROM U", 4) fails DAO 3011 while held QT keeps cached SQL.
            Failure dropX = Fail(Method(dbX, "OpenRecordset", "SELECT * FROM U", DbOpenSnapshot));
            Assert.Equal(FailureKind.Dao, dropX.Kind);
            Assert.Equal(3011, dropX.Number);
            Assert.Equal(unchecked((int)0x800A0BC3), dropX.Scode);
            Assert.Equal(initSqlX, TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(dbX, "QueryDefs"))), "QT"), "SQL"))));

            // Once >= 5000 ms elapses AFTER the peer OS write, dbPageTimeout expires and sees recreated U.
            dbX.Session.AdvanceDiskRefreshClockForTest(5500);
            Assert.True(dbX.Session.IsPageTimeoutExpired(EngineState.DefaultPageTimeoutMs));
            Ok(Method(tdfsX, "Refresh"));
            DispatchObject newUX = Recover<DispatchObject>(Ok(Method(dbX, "OpenRecordset", "SELECT ID, Q FROM U", DbOpenSnapshot)));
            Assert.Equal("x", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(newUX, "Fields"))), "ID"), "Value"))));
            Ok(Method(newUX, "Close"));
        }
        finally
        {
            Ok(Method(dbX, "Close"));
        }
    }

    // =========================================================================
    // 3. r-lock-3-4-txn/write-promote-bulk-update (cdad26b040.a1) calls a:7-33, b:6-45
    // =========================================================================

    [Fact]
    public void Write_promote_bulk_update_sees_peer_commit_after_3035_and_rollback_while_other_table_stays_stale()
    {
        // evidence/r-lock-3-4-txn/write-promote-bulk-update (cdad26b040.a1 calls a:7-33, b:6-45).
        string path = CopyFixture(RLock34TxnMainAccdbSha, "w196-write-promote-bulk.accdb");

        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DispatchObject wsA = Item(Recover<DispatchObject>(Ok(Get(engA, "Workspaces"))), 0);
        DatabaseObject dbA = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);

        DBEngineObject engB = CreateDaoEngine(fresh: true);
        Ok(Method(engB, "SetOption", 57, 1));
        Ok(Method(engB, "SetOption", 63, 5));
        DatabaseObject dbB = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);

        try
        {
            // Cache table U on a so we verify unrelated table U stays stale across a's Rollback.
            DispatchObject ruPre = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "SELECT N FROM U WHERE ID = 1", DbOpenSnapshot)));
            int initialUN = Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(ruPre, "Fields"))), "N"), "Value")));
            Ok(Method(ruPre, "Close"));

            // Phase 1 (a:7-13, b:6-24): a updates all 64 rows in txn; b gets 3260 on row 64, updates U and inserts ID=400.
            Ok(Method(wsA, "BeginTrans"));
            Ok(Method(dbA, "Execute", "UPDATE T SET V = V + 1", 128));
            Assert.Equal(64, Int32Value(Ok(Get(dbA, "RecordsAffected"))));

            Failure bBlocked = Fail(Method(dbB, "Execute", "UPDATE T SET V = V + 100 WHERE ID = 64", 128));
            Assert.Equal(3260, bBlocked.Number);
            Ok(Method(dbB, "Execute", "UPDATE U SET N = N + 1 WHERE ID = 1", 128));
            Assert.Equal(1, Int32Value(Ok(Get(dbB, "RecordsAffected"))));

            string pad200 = new('x', 200);
            // Cross-process peer b inserts ID=400 while a holds uncommitted UPDATE T in BeginTrans (no shared in-process txn lock).
            CommitExternalOsSql(path, $"INSERT INTO T (ID, N, V, S) VALUES (400, 4000, 0, '{pad200}')");

            // Phase 2 (a:15-26, b:27-45): a rolls back, sets dbMaxLocksPerFile=8, retries UPDATE T -> 3035;
            // b succeeds on ID=64 (+100), updates U, and hits 3022 on duplicate ID=400.
            Ok(Method(wsA, "Rollback"));
            Ok(Method(engA, "SetOption", 62, 8));
            Ok(Method(wsA, "BeginTrans"));
            Failure lockExhausted = Fail(Method(dbA, "Execute", "UPDATE T SET V = V + 1", 128));
            Assert.Equal(3035, lockExhausted.Number);
            Assert.Equal(0, Int32Value(Ok(Get(dbA, "RecordsAffected"))));

            // Verify both cross-process OS commit (matching two-process cdad26b040.a1) and in-process peer U update.
            CommitExternalOsSql(path, "UPDATE T SET V = V + 100 WHERE ID = 64");
            Ok(Method(dbB, "Execute", "UPDATE U SET N = N + 1 WHERE ID = 1", 128));
            Assert.Equal(1, Int32Value(Ok(Get(dbB, "RecordsAffected"))));
            Failure dup400 = Fail(Method(dbB, "Execute", $"INSERT INTO T (ID, N, V, S) VALUES (400, 4000, 0, '{pad200}')", 128));
            Assert.Equal(3022, dup400.Number);

            // Calls a:28-34: a rolls back and reads SUM(V) = 100, COUNT(*) = 65.
            Ok(Method(wsA, "Rollback"));
            DispatchObject sumRs = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "SELECT SUM(V) AS SumV, COUNT(*) AS Cnt FROM T", DbOpenSnapshot)));
            try
            {
                DispatchObject sumFields = Recover<DispatchObject>(Ok(Get(sumRs, "Fields")));
                Assert.Equal(100.0, DoubleValue(Ok(Get(Item(sumFields, "SumV"), "Value"))));
                Assert.Equal(65, Int32Value(Ok(Get(Item(sumFields, "Cnt"), "Value"))));
            }
            finally
            {
                Ok(Method(sumRs, "Close"));
            }

            // Unrelated table U (never dirtied by a's rolled-back transaction) stays stale on a until Idle(8).
            DispatchObject ruStale = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "SELECT N FROM U WHERE ID = 1", DbOpenSnapshot)));
            Assert.Equal(initialUN, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(ruStale, "Fields"))), "N"), "Value"))));
            Ok(Method(ruStale, "Close"));

            Ok(Method(engA, "Idle", 8));
            DispatchObject ruFresh = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "SELECT N FROM U WHERE ID = 1", DbOpenSnapshot)));
            Assert.Equal(initialUN + 2, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(ruFresh, "Fields"))), "N"), "Value"))));
            Ok(Method(ruFresh, "Close"));
        }
        finally
        {
            Ok(Method(dbB, "Close"));
            Ok(Method(dbA, "Close"));
        }
    }

    // =========================================================================
    // 4. r-lock-3-4-txn/write-alloc-counter-rollback (e2ab27fc67.a1) calls a:7-43, b:6-35
    // =========================================================================

    [Fact]
    public void Write_alloc_counter_rollback_preserves_peer_inserted_row_5_and_local_table_addnew_does_not_clobber_peer()
    {
        // evidence/r-lock-3-4-txn/write-alloc-counter-rollback (e2ab27fc67.a1 calls a:7-43, b:6-35).
        string path = CopyFixture(RLock34TxnMainAccdbSha, "w196-alloc-counter-rollback.accdb");

        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DispatchObject wsA = Item(Recover<DispatchObject>(Ok(Get(engA, "Workspaces"))), 0);
        DatabaseObject dbA = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);

        DBEngineObject engB = CreateDaoEngine(fresh: true);
        Ok(Method(engB, "SetOption", 57, 1));
        Ok(Method(engB, "SetOption", 63, 5));
        DatabaseObject dbB = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);

        try
        {
            // a:7-20: BeginTrans -> AddNew (ID=3) -> Update -> Close.
            Ok(Method(wsA, "BeginTrans"));
            DispatchObject a1 = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "SELECT * FROM C", DbOpenDynaset)));
            DispatchObject a1f = Recover<DispatchObject>(Ok(Get(a1, "Fields")));
            DispatchObject a1Id = Item(a1f, "ID");
            DispatchObject a1V = Item(a1f, "V");
            Ok(Method(a1, "AddNew"));
            Assert.Equal(3, Int32Value(Ok(Get(a1Id, "Value"))));
            Ok(Put(a1V, "Value", "a-in-txn"));
            Ok(Method(a1, "Update"));
            Assert.Equal(1, Int32Value(Ok(Get(a1Id, "Value"))));
            Ok(Method(a1, "Close"));

            // a:23: Rollback.
            Ok(Method(wsA, "Rollback"));

            // Simulate cross-process peer b consuming ID=4 (failed Update/CancelUpdate) then inserting (5, "b-after-rollback").
            CommitExternalOsActions(path, stagingDb =>
            {
                DispatchObject b1 = Recover<DispatchObject>(Ok(Method(stagingDb, "OpenRecordset", "SELECT * FROM C", DbOpenDynaset)));
                DispatchObject b1f = Recover<DispatchObject>(Ok(Get(b1, "Fields")));
                Ok(Method(b1, "AddNew"));
                Assert.Equal(4, Int32Value(Ok(Get(Item(b1f, "ID"), "Value"))));
                Ok(Method(b1, "CancelUpdate"));
                Ok(Method(b1, "Close"));

                DispatchObject b2 = Recover<DispatchObject>(Ok(Method(stagingDb, "OpenRecordset", "SELECT * FROM C", DbOpenDynaset)));
                DispatchObject b2f = Recover<DispatchObject>(Ok(Get(b2, "Fields")));
                Ok(Method(b2, "AddNew"));
                Assert.Equal(5, Int32Value(Ok(Get(Item(b2f, "ID"), "Value"))));
                Ok(Put(Item(b2f, "V"), "Value", "b-after-rollback"));
                Ok(Method(b2, "Update"));
                Ok(Method(b2, "Close"));
            });

            // a:29-43: AddNew (ID=6) -> Update succeeds -> reads (1,c1), (2,c2), (5,b-after-rollback), (6,a-after-rollback).
            DispatchObject a2 = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "SELECT * FROM C", DbOpenDynaset)));
            DispatchObject a2f = Recover<DispatchObject>(Ok(Get(a2, "Fields")));
            DispatchObject a2Id = Item(a2f, "ID");
            DispatchObject a2V = Item(a2f, "V");
            Ok(Method(a2, "AddNew"));
            Assert.Equal(6, Int32Value(Ok(Get(a2Id, "Value"))));
            Ok(Put(a2V, "Value", "a-after-rollback"));
            Ok(Method(a2, "Update"));
            Ok(Method(a2, "Close"));
            Assert.Equal(
                [(1, "c1"), (2, "c2"), (5, "b-after-rollback"), (6, "a-after-rollback")],
                ReadCRows(dbA));

            // Also verify non-rollback stale-cache case on Table-type RecordsetObject (external OS insert row 7, then a inserts row 8).
            CommitExternalOsActions(path, stagingDb =>
            {
                DispatchObject b3 = Recover<DispatchObject>(Ok(Method(stagingDb, "OpenRecordset", "C", DbOpenTable)));
                DispatchObject b3f = Recover<DispatchObject>(Ok(Get(b3, "Fields")));
                Ok(Method(b3, "AddNew"));
                Assert.Equal(7, Int32Value(Ok(Get(Item(b3f, "ID"), "Value"))));
                Ok(Put(Item(b3f, "V"), "Value", "b-table-7"));
                Ok(Method(b3, "Update"));
                Ok(Method(b3, "Close"));
            });

            DispatchObject a3 = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "C", DbOpenTable)));
            DispatchObject a3f = Recover<DispatchObject>(Ok(Get(a3, "Fields")));
            Ok(Method(a3, "AddNew"));
            Assert.Equal(8, Int32Value(Ok(Get(Item(a3f, "ID"), "Value"))));
            Ok(Put(Item(a3f, "V"), "Value", "a-table-8"));
            Ok(Method(a3, "Update"));
            Ok(Method(a3, "Close"));

            Assert.Equal(
                [(1, "c1"), (2, "c2"), (5, "b-after-rollback"), (6, "a-after-rollback"), (7, "b-table-7"), (8, "a-table-8")],
                ReadCRows(dbA));

            // Also verify in-process sibling engine AddNew/Update preserves rows without clobbering.
            Ok(Method(engB, "Idle", 8));
            DispatchObject b4 = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT * FROM C", DbOpenDynaset)));
            DispatchObject b4f = Recover<DispatchObject>(Ok(Get(b4, "Fields")));
            Ok(Method(b4, "AddNew"));
            Assert.Equal(9, Int32Value(Ok(Get(Item(b4f, "ID"), "Value"))));
            Ok(Put(Item(b4f, "V"), "Value", "b-inproc-9"));
            Ok(Method(b4, "Update"));
            Ok(Method(b4, "Close"));

            DispatchObject a4 = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "SELECT * FROM C", DbOpenDynaset)));
            DispatchObject a4f = Recover<DispatchObject>(Ok(Get(a4, "Fields")));
            Ok(Method(a4, "AddNew"));
            Assert.Equal(10, Int32Value(Ok(Get(Item(a4f, "ID"), "Value"))));
            Ok(Put(Item(a4f, "V"), "Value", "a-inproc-10"));
            Ok(Method(a4, "Update"));
            Ok(Method(a4, "Close"));

            Assert.Equal(
                [(1, "c1"), (2, "c2"), (5, "b-after-rollback"), (6, "a-after-rollback"), (7, "b-table-7"), (8, "a-table-8"), (9, "b-inproc-9"), (10, "a-inproc-10")],
                ReadCRows(dbA));
        }
        finally
        {
            Ok(Method(dbB, "Close"));
            Ok(Method(dbA, "Close"));
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private List<(int Id, string Val)> ReadCRows(DatabaseObject db)
    {
        var rows = new List<(int, string)>();
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, V FROM C ORDER BY ID", DbOpenSnapshot)));
        try
        {
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            DispatchObject fId = Item(flds, 0);
            DispatchObject fV = Item(flds, 1);
            while (!BoolValue(Ok(Get(rs, "EOF"))))
            {
                rows.Add((Int32Value(Ok(Get(fId, "Value"))), TextValue(Ok(Get(fV, "Value")))));
                Ok(Method(rs, "MoveNext"));
            }
        }
        finally
        {
            Ok(Method(rs, "Close"));
        }
        return rows;
    }

    private void CommitExternalOsSql(string sharedPath, params string[] statements) =>
        CommitExternalOsActions(sharedPath, stagingDb =>
        {
            foreach (string sql in statements)
            {
                Ok(Method(stagingDb, "Execute", sql, 128));
            }
        });

    private void CommitExternalOsActions(string sharedPath, Action<DatabaseObject> action)
    {
        string stagingPath = TempPath(".accdb");
        using (var src = new FileStream(sharedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var dst = new FileStream(stagingPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            src.CopyTo(dst);
        }

        DBEngineObject engExternal = CreateDaoEngine(fresh: true);
        DatabaseObject dbStaging = OpenDaoPath(stagingPath, exclusive: false, readOnly: false, engine: engExternal);
        try
        {
            action(dbStaging);
        }
        finally
        {
            Ok(Method(dbStaging, "Close"));
        }

        byte[] committedImage = File.ReadAllBytes(stagingPath);
        using var fs = new FileStream(sharedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        fs.Position = 0;
        fs.Write(committedImage, 0, committedImage.Length);
        fs.SetLength(committedImage.Length);
        fs.Flush(flushToDisk: true);
    }

    private static byte[] ExtractEvidenceSnapshot(string folder, string question, string targetLabel)
    {
        string dir = Path.Combine(DeclarationGenerationTests.Root(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(static f => f, StringComparer.Ordinal).First();
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && string.Equals(currentLabel, targetLabel, StringComparison.Ordinal)
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                byte[] bytes = Convert.FromHexString(bytesEl.GetString()!);
                if (bytes.Length >= 4096)
                {
                    return bytes;
                }
            }
        }
        throw new InvalidOperationException($"Snapshot '{targetLabel}' not found in {recordPath}");
    }

    private static int GetRowsCount(nint psa)
    {
        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
        Assert.Equal(2, shape.Length);
        return shape[1].Count;
    }

    private static string GetRowsText(nint psa, int col, int row)
    {
        NativeVariant* cell = (NativeVariant*)SafeArrays.ElementPointer(psa, col, row);
        Assert.Equal(VarType.Bstr, (VarType)cell->Vt);
        return new string(Bstrs.Chars(cell->Pointer));
    }

    private static int GetRowsInt32(nint psa, int col, int row)
    {
        NativeVariant* cell = (NativeVariant*)SafeArrays.ElementPointer(psa, col, row);
        Assert.Equal(VarType.I4, (VarType)cell->Vt);
        return unchecked((int)cell->Int64);
    }

    private static byte[] ReadByteArray(CallResult res)
    {
        try
        {
            NativeVariant* v = res.Value!.Pointer;
            Assert.Equal(VarType.Array | VarType.UI1, (VarType)v->Vt);
            nint psa = v->Pointer;
            (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
            Assert.Single(shape);
            int len = shape[0].Count;
            byte* ptr = (byte*)SafeArrays.ElementPointer(psa, shape[0].Lower);
            byte[] bytes = new byte[len];
            new ReadOnlySpan<byte>(ptr, len).CopyTo(bytes);
            return bytes;
        }
        finally
        {
            res.Value?.Dispose();
        }
    }

    private static void AssertNotModelled(CallResult res, string expectedName)
    {
        Failure f = Fail(res);
        Assert.Equal(FailureKind.NotModelled, f.Kind);
        Assert.Contains(expectedName, f.Description, StringComparison.Ordinal);
    }
}
