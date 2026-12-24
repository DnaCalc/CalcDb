using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Foundation;

namespace CalcDb.Com.Tests;

/// <summary>
/// End-to-end managed COM tests for Wave 182 Track 2 (<c>R-ADO-1</c>, <c>ADO-CURSOR</c>, <c>ADO-BATCH</c>,
/// <c>ADO-BATCH-SCOPE</c>, <c>ADO-VALUES</c>, <c>R-OLEDB-1</c>, <c>OLE-UPDATE</c>):
/// <list type="bullet">
/// <item>ADO depth-0 <c>Jet OLEDB:Page Timeout</c> (5000 ms) cross-connection visibility on server keyset/dynamic
/// <c>Recordset.MoveFirst()</c> and <c>Recordset.Requery()</c>, replaying both rounds of
/// <c>evidence/r-q-ado-misc/cursor-external-visibility</c> (<c>2f25fa0c3d.a1</c>) plus negative boundaries
/// (<c>&lt; 5000 ms</c> staleness per <c>evidence/r-oledb-odbc/update-others-visible</c> <c>dd3de677e8.a1</c>,
/// depth-1 <c>BeginTrans</c> guard, direct static <c>Requery()</c>, and empty-keyset <c>MoveFirst()</c>).</item>
/// <item>Regression verification of the non-stale-cache semantics in
/// <c>evidence/r-q-ado-misc/batch-conflict-last</c> (<c>db26b48c2f.a1</c>),
/// <c>evidence/r-q-ado-misc/batch-scope-current</c> (<c>0644b593d8.a1</c>),
/// <c>evidence/r-q-ado-misc/batch-scope-pending-deletes</c> (<c>8b3beda486.a1</c>),
/// <c>evidence/r-q-ado-misc/values-witness-client-batch</c> (<c>226dc9e511.a1</c>), and
/// <c>evidence/r-q-ado-misc/values-witness-keyset</c> (<c>d13e93ae91.a1</c>) (whose final fresh-<c>Mode=1</c>
/// no-pause reads are documented <c>qualified.md</c> defect a unemulated ACE lazy-flush races).</item>
/// </list>
/// </summary>
public sealed class Wave182ComAdoCursorExternalVisibilityTests : ComManagedTestBase
{
    private const string AdoMiscMainAccdbSha = "8ce44b486c3496e0903cdeae890bbe83fc1709ca82f353ca7c0175c34a91fbea";
    private static readonly Guid IidRowset = new("0C733A7C-2A1C-11CE-ADE5-00AA0044773D");

    [Fact]
    public void R_q_ado_misc_cursor_external_visibility_both_rounds_2f25fa0c3d()
    {
        // Replays evidence/r-q-ado-misc/cursor-external-visibility (2f25fa0c3d.a1 calls 3-166):
        // Two connections ca and cb on r-q-ado-misc-main.accdb; ca opens k (2,1,3), s (2,3,1), d (2,2,3), c (3,3,1).
        // Round 1: cb updates ID=2 -> L=999, inserts ('x11','new1',1) [ID=11], deletes ID=3.
        //   - At 0 s: k, s, d, c all read pre-write snapshot (ID=2 -> L=20, ID=3 readable, no ID=11).
        //   - After 8000 ms (>= 5000 ms PageTimeout): k and d see L=999 and 0x80040E23 "Record is deleted."
        //     (HelpContext=5003167, IID_IRowset) on all 4 fields of ID=3, without seeing ID=11;
        //     s and c stay on their original snapshots.
        //   - After Requery: all 4 see IDs [1, 2(999), 4..10, 11]; d.RecordCount == -1, others == 10.
        // Round 2: cb updates ID=4 -> L=888, inserts ('x12','new2',2) [ID=12], deletes ID=5.
        //   - Same 0 s stale -> 8000 ms keyset/dynamic visible -> Requery all 4 visible sequence.
        string path = CopyFixture(AdoMiscMainAccdbSha, ".accdb");
        AdoConnectionObject ca = OpenAceConnection(path);
        AdoConnectionObject cb = OpenAceConnection(path);
        const string sql = "SELECT ID, Code, T, L FROM K ORDER BY ID";

        AdoRecordsetObject k = OpenCursor(ca, sql, cursorLocation: 2, cursorType: 1, lockType: 3);
        AdoRecordsetObject s = OpenCursor(ca, sql, cursorLocation: 2, cursorType: 3, lockType: 1);
        AdoRecordsetObject d = OpenCursor(ca, sql, cursorLocation: 2, cursorType: 2, lockType: 3);
        AdoRecordsetObject c = OpenCursor(ca, sql, cursorLocation: 3, cursorType: 3, lockType: 1);

        // Initial read of all four cursors (calls 25-44).
        AssertRows(k, expectedRecordCount: 10, [(1, 10), (2, 20), (3, 30), (4, 40), (5, 10), (6, 20), (7, 30), (8, 40), (9, 10), (10, 20)]);
        AssertRows(s, expectedRecordCount: 10, [(1, 10), (2, 20), (3, 30), (4, 40), (5, 10), (6, 20), (7, 30), (8, 40), (9, 10), (10, 20)]);
        AssertRows(d, expectedRecordCount: -1, [(1, 10), (2, 20), (3, 30), (4, 40), (5, 10), (6, 20), (7, 30), (8, 40), (9, 10), (10, 20)]);
        AssertRows(c, expectedRecordCount: 10, [(1, 10), (2, 20), (3, 30), (4, 40), (5, 10), (6, 20), (7, 30), (8, 40), (9, 10), (10, 20)]);

        // Round 1 external writes on cb (calls 45-67).
        Ok(Method(cb, "Execute", "UPDATE K SET L = 999 WHERE ID = 2", null, 129));
        Ok(Method(cb, "Execute", "INSERT INTO K (Code, T, L) VALUES ('x11', 'new1', 1)", null, 129));
        Ok(Method(cb, "Execute", "DELETE FROM K WHERE ID = 3", null, 129));

        // 0 s re-read on ca: all 4 still see old cached pages (calls 68-79).
        (int? Id, int? L)[] r1Before = [(1, 10), (2, 20), (3, 30), (4, 40), (5, 10), (6, 20), (7, 30), (8, 40), (9, 10), (10, 20)];
        Ok(Method(k, "MoveFirst"));
        AssertRows(k, expectedRecordCount: 10, r1Before);
        Ok(Method(s, "MoveFirst"));
        AssertRows(s, expectedRecordCount: 10, r1Before);
        Ok(Method(d, "MoveFirst"));
        AssertRows(d, expectedRecordCount: -1, r1Before);
        Ok(Method(c, "MoveFirst"));
        AssertRows(c, expectedRecordCount: 10, r1Before);

        // Call 80: pause 8000 ms (>= 5000 ms PageTimeout).
        ca.OpenSession!.Core.AdvanceDiskRefreshClockForTest(8000);

        // Calls 81-92: k and d see L=999 and Record is deleted on row index 2 (ID=3), without ID=11; s and c stay stale.
        (int? Id, int? L)[] r1AfterPauseKeyset = [(1, 10), (2, 999), (null, null), (4, 40), (5, 10), (6, 20), (7, 30), (8, 40), (9, 10), (10, 20)];
        Ok(Method(k, "MoveFirst"));
        AssertRows(k, expectedRecordCount: 10, r1AfterPauseKeyset);
        Ok(Method(s, "MoveFirst"));
        AssertRows(s, expectedRecordCount: 10, r1Before);
        Ok(Method(d, "MoveFirst"));
        AssertRows(d, expectedRecordCount: -1, r1AfterPauseKeyset);
        Ok(Method(c, "MoveFirst"));
        AssertRows(c, expectedRecordCount: 10, r1Before);

        // Calls 93-104: Requery on all 4 surfaces update, delete, and insert.
        (int? Id, int? L)[] r1Requeried = [(1, 10), (2, 999), (4, 40), (5, 10), (6, 20), (7, 30), (8, 40), (9, 10), (10, 20), (11, 1)];
        Ok(Method(k, "Requery"));
        AssertRows(k, expectedRecordCount: 10, r1Requeried);
        Ok(Method(s, "Requery"));
        AssertRows(s, expectedRecordCount: 10, r1Requeried);
        Ok(Method(d, "Requery"));
        AssertRows(d, expectedRecordCount: -1, r1Requeried);
        Ok(Method(c, "Requery"));
        AssertRows(c, expectedRecordCount: 10, r1Requeried);

        // Round 2 external writes on cb (calls 105-127).
        Ok(Method(cb, "Execute", "UPDATE K SET L = 888 WHERE ID = 4", null, 129));
        Ok(Method(cb, "Execute", "INSERT INTO K (Code, T, L) VALUES ('x12', 'new2', 2)", null, 129));
        Ok(Method(cb, "Execute", "DELETE FROM K WHERE ID = 5", null, 129));

        // Calls 128-139: 0 s re-read stays stale across all 4.
        Ok(Method(k, "MoveFirst"));
        AssertRows(k, expectedRecordCount: 10, r1Requeried);
        Ok(Method(s, "MoveFirst"));
        AssertRows(s, expectedRecordCount: 10, r1Requeried);
        Ok(Method(d, "MoveFirst"));
        AssertRows(d, expectedRecordCount: -1, r1Requeried);
        Ok(Method(c, "MoveFirst"));
        AssertRows(c, expectedRecordCount: 10, r1Requeried);

        // Call 140: pause 8000 ms.
        ca.OpenSession!.Core.AdvanceDiskRefreshClockForTest(8000);

        // Calls 141-152: k and d see ID=4 -> 888 and ID=5 (row index 3) deleted, without ID=12; s and c stay stale.
        (int? Id, int? L)[] r2AfterPauseKeyset = [(1, 10), (2, 999), (4, 888), (null, null), (6, 20), (7, 30), (8, 40), (9, 10), (10, 20), (11, 1)];
        Ok(Method(k, "MoveFirst"));
        AssertRows(k, expectedRecordCount: 10, r2AfterPauseKeyset);
        Ok(Method(s, "MoveFirst"));
        AssertRows(s, expectedRecordCount: 10, r1Requeried);
        Ok(Method(d, "MoveFirst"));
        AssertRows(d, expectedRecordCount: -1, r2AfterPauseKeyset);
        Ok(Method(c, "MoveFirst"));
        AssertRows(c, expectedRecordCount: 10, r1Requeried);

        // Calls 153-164: Requery on all 4 surfaces Round 2 update, delete, and insert.
        (int? Id, int? L)[] r2Requeried = [(1, 10), (2, 999), (4, 888), (6, 20), (7, 30), (8, 40), (9, 10), (10, 20), (11, 1), (12, 2)];
        Ok(Method(k, "Requery"));
        AssertRows(k, expectedRecordCount: 10, r2Requeried);
        Ok(Method(s, "Requery"));
        AssertRows(s, expectedRecordCount: 10, r2Requeried);
        Ok(Method(d, "Requery"));
        AssertRows(d, expectedRecordCount: -1, r2Requeried);
        Ok(Method(c, "Requery"));
        AssertRows(c, expectedRecordCount: 10, r2Requeried);

        Ok(Method(k, "Close"));
        Ok(Method(s, "Close"));
        Ok(Method(d, "Close"));
        Ok(Method(c, "Close"));
        Ok(Method(ca, "Close"));
        Ok(Method(cb, "Close"));
    }

    [Fact]
    public void Ado_PageTimeout_boundaries_below_threshold_direct_static_requery_depth1_txn_and_empty_keyset()
    {
        string path = CopyFixture(AdoMiscMainAccdbSha, ".accdb");
        AdoConnectionObject ca = OpenAceConnection(path);
        AdoConnectionObject cb = OpenAceConnection(path);
        const string sql = "SELECT ID, L FROM K WHERE ID = 1";

        AdoRecordsetObject k = OpenCursor(ca, sql, cursorLocation: 2, cursorType: 1, lockType: 3);
        AdoRecordsetObject s = OpenCursor(ca, sql, cursorLocation: 2, cursorType: 3, lockType: 1);
        AdoRecordsetObject c = OpenCursor(ca, sql, cursorLocation: 3, cursorType: 3, lockType: 1);
        AdoRecordsetObject emptyK = OpenCursor(ca, "SELECT ID, L FROM K WHERE ID = 9999", cursorLocation: 2, cursorType: 1, lockType: 3);

        Assert.Equal(10, ReadFieldInt32(k, "L"));
        Assert.Equal(10, ReadFieldInt32(s, "L"));
        Assert.Equal(10, ReadFieldInt32(c, "L"));

        // External write on cb.
        Ok(Method(cb, "Execute", "UPDATE K SET L = 777 WHERE ID = 1", null, 129));

        // 1. Just below 5000 ms PageTimeout: MoveFirst and Requery stay stale (preserving evidence/r-oledb-odbc/update-others-visible).
        ca.OpenSession!.Core.AdvanceDiskRefreshClockForTest(4000);
        Ok(Method(k, "MoveFirst"));
        Assert.Equal(10, ReadFieldInt32(k, "L"));
        Ok(Method(s, "Requery"));
        Assert.Equal(10, ReadFieldInt32(s, "L"));
        Ok(Method(c, "Requery"));
        Assert.Equal(10, ReadFieldInt32(c, "L"));

        // 2. Empty-keyset MoveFirst after >= 5000 ms fails 0x800A0BCD without refreshing ca's cache.
        ca.OpenSession!.Core.AdvanceDiskRefreshClockForTest(2000);
        Failure emptyFirst = Fail(Method(emptyK, "MoveFirst"));
        Assert.Equal(unchecked((int)0x800A0BCD), emptyFirst.Scode);
        Assert.True(ca.OpenSession!.Core.IsPageTimeoutExpired(AdoOpenSession.DefaultPageTimeoutMs));

        // 3. Inside an explicit transaction (Depth == 1), neither keyset MoveFirst nor static Requery triggers depth-0 PageTimeout refresh.
        Ok(Method(ca, "BeginTrans"));
        Ok(Method(k, "MoveFirst"));
        Assert.Equal(10, ReadFieldInt32(k, "L"));
        Ok(Method(s, "Requery"));
        Assert.Equal(10, ReadFieldInt32(s, "L"));
        Ok(Method(ca, "RollbackTrans"));

        // 4. At depth 0 after >= 5000 ms, direct static Requery (without a preceding keyset MoveFirst) refreshes and observes 777.
        Ok(Method(c, "Requery"));
        Assert.Equal(777, ReadFieldInt32(c, "L"));
        Ok(Method(k, "MoveFirst"));
        Assert.Equal(777, ReadFieldInt32(k, "L"));

        // 5. Second external write + direct server-static Requery after >= 5000 ms refreshes independently.
        Ok(Method(cb, "Execute", "UPDATE K SET L = 888 WHERE ID = 1", null, 129));
        ca.OpenSession!.Core.AdvanceDiskRefreshClockForTest(6000);
        Ok(Method(s, "Requery"));
        Assert.Equal(888, ReadFieldInt32(s, "L"));

        // 6. Third external write while k is already positioned on row 0 (with cached _fetchedRawRow):
        // standalone k.MoveFirst() after >= 5000 ms (no preceding Requery) refreshes ca and invalidates _fetchedRawRow.
        Assert.Equal(777, ReadFieldInt32(k, "L"));
        Ok(Method(cb, "Execute", "UPDATE K SET L = 999 WHERE ID = 1", null, 129));
        ca.OpenSession!.Core.AdvanceDiskRefreshClockForTest(6000);
        Ok(Method(k, "MoveFirst"));
        Assert.Equal(999, ReadFieldInt32(k, "L"));

        Ok(Method(emptyK, "Close"));
        Ok(Method(k, "Close"));
        Ok(Method(s, "Close"));
        Ok(Method(c, "Close"));
        Ok(Method(ca, "Close"));
        Ok(Method(cb, "Close"));
    }

    [Fact]
    public void R_q_ado_misc_batch_and_witness_non_defect_a_semantics_verified()
    {
        // Verifies the non-defect-a core ADO semantics of:
        // - evidence/r-q-ado-misc/batch-conflict-last (db26b48c2f.a1 calls 23-126): Resync(3,1) + UpdateBatch(3) commits stage3
        // - evidence/r-q-ado-misc/batch-scope-current (0644b593d8.a1 calls 14-77): UpdateBatch(1) leaves Filter=1 count=2
        // - evidence/r-q-ado-misc/batch-scope-pending-deletes (8b3beda486.a1 calls 14-91): Filter=1 count=3, UpdateBatch(2), Clone edit + UpdateBatch(3)
        // - evidence/r-q-ado-misc/values-witness-client-batch (226dc9e511.a1 calls 30-125): 0x80040E38 -> Resync(3,1) -> 120 -> 130
        // - evidence/r-q-ado-misc/values-witness-keyset (d13e93ae91.a1 calls 30-116): 3197 -> OriginalValue=110 -> CancelUpdate -> 130
        // (In each probe, the final Mode=1 connection opened with no pause while cn stays open hit ACE's unemulated lazy-flush race, qualified.md defect a.)

        // 1. batch-conflict-last
        {
            string path = CopyFixture(AdoMiscMainAccdbSha, ".accdb");
            AdoConnectionObject cn = OpenAceConnection(path);
            AdoConnectionObject cb = OpenAceConnection(path);
            AdoRecordsetObject rs = OpenCursor(cn, "SELECT ID, T FROM K WHERE ID <= 5 ORDER BY ID", 3, 3, 4);

            StageText(rs, 0, "stage1");
            StageText(rs, 1, "stage2");
            StageText(rs, 2, "stage3");
            Ok(Method(cb, "Execute", "UPDATE K SET T = 'external3' WHERE ID = 3", null, 129));

            Failure conflict = Fail(Method(rs, "UpdateBatch", 3));
            Assert.Equal(unchecked((int)0x80040E38), conflict.Scode);
            Assert.Equal(1, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(cn, "Errors"))), "Count"))));
            Ok(Method(rs, "Resync", 3, 1));
            Ok(Method(rs, "UpdateBatch", 3));
            Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(cn, "Errors"))), "Count"))));
            Ok(Method(rs, "Close"));
            Ok(Method(cb, "Close"));
            Ok(Method(cn, "Close"));

            AdoConnectionObject verify = OpenAceConnection(path, mode: 1);
            AdoRecordsetObject vr = Recover<AdoRecordsetObject>(Ok(Method(verify, "Execute", "SELECT T FROM K WHERE ID = 3")));
            Assert.Equal("stage3", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(vr, "Fields"))), 0), "Value"))));
            Ok(Method(vr, "Close"));
            Ok(Method(verify, "Close"));
        }

        // 2. batch-scope-current
        {
            string path = CopyFixture(AdoMiscMainAccdbSha, ".accdb");
            AdoConnectionObject cn = OpenAceConnection(path);
            AdoRecordsetObject rs = OpenCursor(cn, "SELECT ID, T FROM K WHERE ID <= 5 ORDER BY ID", 3, 3, 4);
            StageText(rs, 0, "cur1");
            StageText(rs, 1, "cur2");
            StageText(rs, 2, "cur3");
            Ok(Method(rs, "MoveFirst"));
            Ok(Method(rs, "Move", 1));
            Ok(Method(rs, "UpdateBatch", 1));
            Ok(Put(rs, "Filter", 1));
            Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));
            Ok(Put(rs, "Filter", 0));
            Ok(Method(rs, "UpdateBatch", 3));
            Ok(Method(rs, "Close"));
            Ok(Method(cn, "Close"));

            AdoConnectionObject verify = OpenAceConnection(path, mode: 1);
            AdoRecordsetObject vr = Recover<AdoRecordsetObject>(Ok(Method(verify, "Execute", "SELECT ID, T FROM K WHERE ID <= 3 ORDER BY ID")));
            Assert.Equal("cur1", ReadCurrentTextAndMoveNext(vr, 1));
            Assert.Equal("cur2", ReadCurrentTextAndMoveNext(vr, 1));
            Assert.Equal("cur3", ReadCurrentTextAndMoveNext(vr, 1));
            Ok(Method(vr, "Close"));
            Ok(Method(verify, "Close"));
        }

        // 3. batch-scope-pending-deletes
        {
            string path = CopyFixture(AdoMiscMainAccdbSha, ".accdb");
            AdoConnectionObject cn = OpenAceConnection(path);
            AdoRecordsetObject rs = OpenCursor(cn, "SELECT ID, Code, T FROM K WHERE ID <= 8 ORDER BY ID", 3, 3, 4);
            Ok(Method(rs, "MoveFirst"));
            Ok(Method(rs, "Move", 3));
            Ok(Method(rs, "Delete"));
            StageText(rs, 3, "upd5");
            Ok(Method(rs, "AddNew"));
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            Ok(Put(Item(flds, "Code"), "Value", "q1"));
            Ok(Put(Item(flds, "T"), "Value", "added"));
            Ok(Method(rs, "Update"));
            Ok(Put(rs, "Filter", 1));
            Assert.Equal(3, Int32Value(Ok(Get(rs, "RecordCount"))));
            Ok(Method(rs, "UpdateBatch", 2));
            Ok(Put(rs, "Filter", 0));

            AdoRecordsetObject rc = Recover<AdoRecordsetObject>(Ok(Method(rs, "Clone")));
            StageText(rc, 5, "viaclone");
            Ok(Method(rs, "UpdateBatch", 3));
            Ok(Method(rc, "UpdateBatch", 3));
            Ok(Method(rc, "Close"));
            Ok(Method(rs, "Close"));
            Ok(Method(cn, "Close"));

            AdoConnectionObject verify = OpenAceConnection(path, mode: 1);
            AdoRecordsetObject vr = Recover<AdoRecordsetObject>(Ok(Method(verify, "Execute", "SELECT T FROM K WHERE ID = 7")));
            Assert.Equal("viaclone", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(vr, "Fields"))), 0), "Value"))));
            Ok(Method(vr, "Close"));
            Ok(Method(verify, "Close"));
        }

        // 4. values-witness-client-batch
        {
            string path = CopyFixture(AdoMiscMainAccdbSha, ".accdb");
            AdoConnectionObject cn = OpenAceConnection(path);
            AdoConnectionObject cb = OpenAceConnection(path);
            Ok(Method(cn, "Execute", "UPDATE K SET L = 100 WHERE ID = 1", null, 129));
            AdoRecordsetObject rs = OpenCursor(cn, "SELECT ID, L FROM K WHERE ID = 1", 3, 3, 4);
            DispatchObject fL = Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "L");
            Ok(Put(fL, "Value", 120));
            Ok(Method(cb, "Execute", "UPDATE K SET L = 110 WHERE ID = 1", null, 129));
            Ok(Method(rs, "Update"));
            Assert.Equal(1, Int32Value(Ok(Get(rs, "EditMode"))));
            Assert.Equal(120, Int32Value(Ok(Get(fL, "Value"))));
            Assert.Equal(100, Int32Value(Ok(Get(fL, "OriginalValue"))));
            Assert.Equal(100, Int32Value(Ok(Get(fL, "UnderlyingValue"))));

            Failure conf = Fail(Method(rs, "UpdateBatch", 3));
            Assert.Equal(unchecked((int)0x80040E38), conf.Scode);
            Ok(Method(rs, "Resync", 3, 1));
            Assert.Equal(120, Int32Value(Ok(Get(fL, "Value"))));
            Assert.Equal(100, Int32Value(Ok(Get(fL, "OriginalValue"))));
            Assert.Equal(110, Int32Value(Ok(Get(fL, "UnderlyingValue"))));

            Ok(Method(rs, "UpdateBatch", 3));
            Assert.Equal(120, Int32Value(Ok(Get(fL, "Value"))));
            Assert.Equal(120, Int32Value(Ok(Get(fL, "OriginalValue"))));
            Assert.Equal(120, Int32Value(Ok(Get(fL, "UnderlyingValue"))));

            Ok(Put(fL, "Value", 130));
            Ok(Method(rs, "UpdateBatch", 3));
            Assert.Equal(130, Int32Value(Ok(Get(fL, "Value"))));
            Assert.Equal(130, Int32Value(Ok(Get(fL, "OriginalValue"))));
            Assert.Equal(130, Int32Value(Ok(Get(fL, "UnderlyingValue"))));
            Ok(Method(rs, "Close"));
            Ok(Method(cb, "Close"));
            Ok(Method(cn, "Close"));
        }

        // 5. values-witness-keyset
        {
            string path = CopyFixture(AdoMiscMainAccdbSha, ".accdb");
            AdoConnectionObject cn = OpenAceConnection(path);
            AdoConnectionObject cb = OpenAceConnection(path);
            Ok(Method(cn, "Execute", "UPDATE K SET L = 100 WHERE ID = 1", null, 129));
            AdoRecordsetObject rs = OpenCursor(cn, "SELECT ID, L FROM K WHERE ID = 1", 2, 1, 3);
            DispatchObject fL = Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "L");
            Ok(Put(fL, "Value", 120));
            Assert.Equal(120, Int32Value(Ok(Get(fL, "Value"))));
            Assert.Equal(100, Int32Value(Ok(Get(fL, "OriginalValue"))));
            Ok(Method(cb, "Execute", "UPDATE K SET L = 110 WHERE ID = 1", null, 129));
            Assert.Equal(unchecked((int)0x800A0CB3), Fail(Get(fL, "UnderlyingValue")).Scode);

            Failure updFail = Fail(Method(rs, "Update"));
            Assert.Equal(unchecked((int)0x80040E21), updFail.Scode);
            Assert.Equal(5003197, updFail.HelpContext);
            Assert.Equal(1, Int32Value(Ok(Get(rs, "EditMode"))));
            Assert.Equal(120, Int32Value(Ok(Get(fL, "Value"))));
            Assert.Equal(110, Int32Value(Ok(Get(fL, "OriginalValue"))));

            Ok(Method(rs, "CancelUpdate"));
            Assert.Equal(0, Int32Value(Ok(Get(rs, "EditMode"))));
            Assert.Equal(110, Int32Value(Ok(Get(fL, "Value"))));
            Assert.Equal(110, Int32Value(Ok(Get(fL, "OriginalValue"))));

            Ok(Put(fL, "Value", 130));
            Ok(Method(rs, "Update"));
            Assert.Equal(0, Int32Value(Ok(Get(rs, "EditMode"))));
            Assert.Equal(130, Int32Value(Ok(Get(fL, "Value"))));
            Assert.Equal(130, Int32Value(Ok(Get(fL, "OriginalValue"))));
            Ok(Method(rs, "Close"));
            Ok(Method(cb, "Close"));
            Ok(Method(cn, "Close"));
        }
    }

    private AdoRecordsetObject OpenCursor(AdoConnectionObject cn, string sql, int cursorLocation, int cursorType, int lockType)
    {
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", cursorLocation));
        Ok(Method(rs, "Open", sql, cn, cursorType, lockType, 1));
        Assert.Equal(1, Int32Value(Ok(Get(rs, "State"))));
        return rs;
    }

    private void StageText(AdoRecordsetObject rs, int rowOffset, string value)
    {
        Ok(Method(rs, "MoveFirst"));
        Ok(Method(rs, "Move", rowOffset));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Ok(Put(Item(flds, "T"), "Value", value));
    }

    private int ReadFieldInt32(AdoRecordsetObject rs, string name) =>
        Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), name), "Value")));

    private string ReadCurrentTextAndMoveNext(AdoRecordsetObject rs, int ordinal)
    {
        string text = TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), ordinal), "Value")));
        Ok(Method(rs, "MoveNext"));
        return text;
    }

    private void AssertRows(AdoRecordsetObject rs, int expectedRecordCount, (int? Id, int? L)[] expected)
    {
        Assert.Equal(expectedRecordCount, Int32Value(Ok(Get(rs, "RecordCount"))));
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            Assert.Equal(4, Int32Value(Ok(Get(flds, "Count"))));
            if (expected[i].Id is null)
            {
                for (int col = 0; col < 4; col++)
                {
                    Failure del = Fail(Get(Item(flds, col), "Value"));
                    Assert.Equal(unchecked((int)0x80040E23), del.Scode);
                    Assert.Equal("Microsoft Access Database Engine", del.Source);
                    Assert.Equal("Record is deleted.", del.Description);
                    Assert.Equal(5003167, del.HelpContext);
                    Assert.Equal(IidRowset, del.ErrorInfoIid);
                }
            }
            else
            {
                Assert.Equal(expected[i].Id!.Value, Int32Value(Ok(Get(Item(flds, 0), "Value"))));
                Assert.Equal(expected[i].L!.Value, Int32Value(Ok(Get(Item(flds, 3), "Value"))));
            }
            Ok(Method(rs, "MoveNext"));
        }
        Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
    }
}
