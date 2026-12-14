using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 80 ACE 16 COM DAO parity tests (<c>W-08</c>, <c>R-DAO-1</c>, <c>R-TXN-1</c>):
/// <list type="bullet">
/// <item>Surviving cloned SELECT dynaset <c>RecordCount</c> after clone-close transaction abort drops appended keyset
/// rows from the rolled-back level (<c>evidence/r-def-cat-txn/txn-close-original-recordset-while-clone-holds-level</c>,
/// <c>376ee07e15.a1</c> calls 7-37).</item>
/// <item><c>Database.Relations.Append</c> preserves prior member order and appends newly created relations at the end
/// until <c>Refresh()</c> or a fresh <c>Database</c> open reloads in database collation order
/// (<c>evidence/r-def-cat-txn/create-rel-accdb</c>, <c>a26b4fd7f6.a1</c> calls 19-61;
/// <c>evidence/r-def-cat-txn/cat-drop-table-in-relation</c>, <c>53e902b4c1.a1</c> calls 7-8).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave80ComDaoAdoAceParityTests : ComManagedTestBase
{
    [Fact]
    public void Dao_SelectDynasetClone_RollbackOnOriginalRelease_DropsAppendedKeysetRowFromRecordCount()
    {
        // Replays evidence/r-def-cat-txn/txn-close-original-recordset-while-clone-holds-level (376ee07e15.a1 calls 3-37).
        string path = TempPath("w80_txn_clone_recordcount.accdb");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = CreateDaoDatabase(path, engine: eng);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, V LONG)"));
        Ok(Method(db, "Execute", "INSERT INTO T (V) VALUES (10)", 128));

        DispatchObject wss = Recover<DispatchObject>(Ok(Get(eng, "Workspaces")));
        DispatchObject ws = Item(wss, 0);
        // Hold rs manually so we can perform its final COM Release mid-test (call 19) without double-release on Dispose.
        CallResult rsRes = Ok(Method(db, "OpenRecordset", "SELECT * FROM T ORDER BY ID", 2));
        nint rsPtr = rsRes.Scalar.Pointer;
        SelectRecordsetObject rs = ComObject.Recover<SelectRecordsetObject>(rsPtr);
        bool rsReleased = false;
        try
        {
            SelectRecordsetObject cl = Recover<SelectRecordsetObject>(Ok(Method(rs, "Clone")));
            DispatchObject cf = Recover<DispatchObject>(Ok(Get(cl, "Fields")));
            DispatchObject cv = Item(cf, "V");

            Ok(Method(ws, "BeginTrans"));
            Ok(Method(cl, "AddNew"));
            Ok(Put(cv, "Value", 7));
            Ok(Method(cl, "Update"));
            Assert.Equal(2, Int32Value(Ok(Get(cl, "RecordCount"))));

            // Call 18: rs.Close() fails 3246 ("Operation not supported in transactions.") without aborting yet;
            // Call 19: final Release of rs aborts the transaction level.
            Failure closeFail = Fail(Method(rs, "Close"));
            Assert.Equal(unchecked((int)0x800A0CAE), closeFail.Scode); // 3246
            Assert.Equal("DAO.Recordset", closeFail.Source);
            Assert.Equal(0, Marshal.Release(rsPtr));
            rsReleased = true;

            // Call 23: ws.Rollback() now fails 3034 because release of rs already rolled back level 1.
            Failure rbFail = Fail(Method(ws, "Rollback"));
            Assert.Equal(unchecked((int)0x800A0BDA), rbFail.Scode); // 3034
            Assert.Equal("DAO.Workspace", rbFail.Source);

            // Calls 27-29: fresh snapshot sees only the pre-transaction row (ID=1, V=10).
            SelectRecordsetObject fresh = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T ORDER BY ID", 4)));
            Assert.False(BoolValue(Ok(Get(fresh, "EOF"))));
            DispatchObject ff = Recover<DispatchObject>(Ok(Get(fresh, "Fields")));
            Assert.Equal(1, Int32Value(Ok(Get(Item(ff, "ID"), "Value"))));
            Assert.Equal(10, Int32Value(Ok(Get(Item(ff, "V"), "Value"))));
            Ok(Method(fresh, "MoveNext"));
            Assert.True(BoolValue(Ok(Get(fresh, "EOF"))));
            Ok(Method(fresh, "Close"));

            // Calls 31-32: surviving clone RecordCount is 1 (appended keyset slot rolled back) and EOF is False.
            Assert.Equal(1, Int32Value(Ok(Get(cl, "RecordCount"))));
            Assert.False(BoolValue(Ok(Get(cl, "EOF"))));

            Ok(Method(cl, "Close"));
            Ok(Method(db, "Close"));
        }
        finally
        {
            if (!rsReleased)
            {
                Marshal.Release(rsPtr);
            }
        }
    }

    [Fact]
    public void Dao_SelectDynaset_NestedCommitPromotesAppendedSlot_OuterRollbackDropsIt()
    {
        // W-08 / R-TXN-1: verifies SelectKeysetState.PromoteFrame on inner CommitTrans followed by RollbackFrame on
        // outer Rollback (coherence companion to txn-close-original-recordset-while-clone-holds-level 376ee07e15.a1).
        string path = TempPath("w80_nested_promote_rollback.accdb");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = CreateDaoDatabase(path, engine: eng);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, V LONG)"));
        Ok(Method(db, "Execute", "INSERT INTO T (V) VALUES (10)", 128));

        DispatchObject wss = Recover<DispatchObject>(Ok(Get(eng, "Workspaces")));
        DispatchObject ws = Item(wss, 0);
        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T ORDER BY ID", 2)));
        DispatchObject rf = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject rv = Item(rf, "V");

        Ok(Method(ws, "BeginTrans")); // level 1
        Ok(Method(ws, "BeginTrans")); // level 2
        Ok(Method(rs, "AddNew"));
        Ok(Put(rv, "Value", 20));
        Ok(Method(rs, "Update"));
        Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));

        // Inner commit promotes the appended slot from level 2 to level 1.
        Ok(Method(ws, "CommitTrans"));
        Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));

        // Outer rollback discards the promoted slot as well.
        Ok(Method(ws, "Rollback"));
        Assert.Equal(1, Int32Value(Ok(Get(rs, "RecordCount"))));
        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));

        Ok(Method(rs, "Close"));
        Ok(Method(db, "Close"));
    }

    [Fact]
    public void Dao_RelationsAppend_PreservesAppendOrderUntilRefreshOrReopen()
    {
        // Replays evidence/r-def-cat-txn/create-rel-accdb (a26b4fd7f6.a1 calls 3-61) and verifies collation order after
        // Refresh() and fresh Database open (evidence/r-def-cat-txn/cat-drop-table-in-relation 53e902b4c1.a1 calls 7-8).
        string path = TempPath("w80_create_rel_order.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE Parent (ID LONG CONSTRAINT PK_Parent PRIMARY KEY, Name TEXT(20))"));
        Ok(Method(db, "Execute", "CREATE TABLE Child (ID COUNTER CONSTRAINT PK_Child PRIMARY KEY, PID LONG, V LONG)"));
        Ok(Method(db, "Execute", "CREATE TABLE ChildCD (ID COUNTER CONSTRAINT PK_ChildCD PRIMARY KEY, PID LONG, V LONG)"));
        Ok(Method(db, "Execute", "CREATE TABLE ChildCU (ID COUNTER CONSTRAINT PK_ChildCU PRIMARY KEY, PID LONG, V LONG)"));

        AppendSingleFieldRelation(db, "R_Child", "Parent", "Child", 0);
        AppendSingleFieldRelation(db, "R_CD", "Parent", "ChildCD", 4096);
        AppendSingleFieldRelation(db, "R_CU", "Parent", "ChildCU", 256);

        // Calls 55-56 of create-rel-accdb: before Refresh/reopen, db.Relations preserves append order.
        DispatchObject rels = Recover<DispatchObject>(Ok(Get(db, "Relations")));
        Assert.Equal(3, Int16Value(Ok(Get(rels, "Count"))));
        Assert.Equal("R_Child", TextValue(Ok(Get(Item(rels, 0), "Name"))));
        Assert.Equal("Child", TextValue(Ok(Get(Item(rels, 0), "ForeignTable"))));
        Assert.Equal(0, Int32Value(Ok(Get(Item(rels, 0), "Attributes"))));

        Assert.Equal("R_CD", TextValue(Ok(Get(Item(rels, 1), "Name"))));
        Assert.Equal("ChildCD", TextValue(Ok(Get(Item(rels, 1), "ForeignTable"))));
        Assert.Equal(4096, Int32Value(Ok(Get(Item(rels, 1), "Attributes"))));

        Assert.Equal("R_CU", TextValue(Ok(Get(Item(rels, 2), "Name"))));
        Assert.Equal("ChildCU", TextValue(Ok(Get(Item(rels, 2), "ForeignTable"))));
        Assert.Equal(256, Int32Value(Ok(Get(Item(rels, 2), "Attributes"))));

        // Explicit Refresh reloads in database collation order (R_CD, R_Child, R_CU).
        Ok(Method(rels, "Refresh"));
        Assert.Equal("R_CD", TextValue(Ok(Get(Item(rels, 0), "Name"))));
        Assert.Equal("R_Child", TextValue(Ok(Get(Item(rels, 1), "Name"))));
        Assert.Equal("R_CU", TextValue(Ok(Get(Item(rels, 2), "Name"))));

        Ok(Method(db, "Close"));

        // Fresh open also enumerates in database collation order (cat-drop-table-in-relation 53e902b4c1.a1 calls 7-8).
        DatabaseObject db2 = OpenDaoPath(path, readOnly: true);
        DispatchObject rels2 = Recover<DispatchObject>(Ok(Get(db2, "Relations")));
        Assert.Equal(3, Int16Value(Ok(Get(rels2, "Count"))));
        Assert.Equal("R_CD", TextValue(Ok(Get(Item(rels2, 0), "Name"))));
        Assert.Equal("R_Child", TextValue(Ok(Get(Item(rels2, 1), "Name"))));
        Assert.Equal("R_CU", TextValue(Ok(Get(Item(rels2, 2), "Name"))));
        Ok(Method(db2, "Close"));
    }

    private void AppendSingleFieldRelation(DatabaseObject db, string name, string table, string foreignTable, int attributes)
    {
        DispatchObject rel = Recover<DispatchObject>(Ok(Method(db, "CreateRelation", name, table, foreignTable, attributes)));
        DispatchObject relf = Recover<DispatchObject>(Ok(Method(rel, "CreateField", "ID")));
        Ok(Put(relf, "ForeignName", "PID"));
        DispatchObject relfs = Recover<DispatchObject>(Ok(Get(rel, "Fields")));
        Ok(Method(relfs, "Append", relf));
        DispatchObject rels = Recover<DispatchObject>(Ok(Get(db, "Relations")));
        Ok(Method(rels, "Append", rel));
    }
}
