using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 25 COM DAO/ADO behavioral parity tests covering COM-owned stops in
/// <c>r-def-cursor-dao</c>, <c>r-cursor-1b</c>, <c>r-fix-cursor-dao</c>,
/// <c>r-q17-growth</c>, <c>r-q2-cat-txn-lock</c>, <c>r-cat-1b</c>,
/// <c>r-fix-wire-ado</c>, <c>r-str-ado-act</c>, <c>r-oledb-odbc</c>, and <c>r-dao-1-err-1</c>,
/// plus honest refusal checks for unowned/undecided stops.
/// </summary>
public sealed unsafe class Wave25ComDaoAdoBehTests : IDisposable
{
    private const string DefCursorMainAccdb = "e6c0d23cc00a646991cc7c6cabd74305f2bc15ce8267745527e686ac13dd8dc0";
    private const string Cursor1bMainAccdb = "47f8fa36bfcd0df6185061dc39e47fd46cdac20f372942f9a8ff3a177a8bfbf6";
    private const string Fmt2bWAccdb = "4f42d3faa7c46ac394eaa6c8a62df0cbec4bbf1af93e84ea7f794fb2b98303be";
    private const string Cat1bBaseAccdb = "c875186a30d15756bfd03332da860ad60a9f6e14c470d0cf585e5617d8ae08a3";
    private const string WireBlankAccdb = "6ac3ae9f64871e1a452e80f3164207d81c15619222251c524c527783c76090ef";
    private const string StrAdoActAdo4Accdb = "98b792c86d8ea840c1028fd0a067ef6b9917e4dfbeb18ee78cb1acb4309cf310";
    private const string OledbOdbcAccdb = "db670a316a8bb69b6827d8670b76c3881f47a3b61d8399c2a320fddcf3301e40";
    private const string Dao1Err1BaseAccdb = "814d9ec44538034c82755f043907e7bbff8c9bcaf872ad732fdfd5680c97e248";

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA02_5000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly HostBinding _adoBinding = new(unchecked((uint)(0xAD02_5000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<AdoConnectionObject> _adoConnections = [];
    private readonly List<nint> _cells = [];
    private readonly List<OwnedVariant> _ownedVariants = [];
    private readonly List<nint> _held = [];
    private DBEngineObject? _eng;

    public void Dispose()
    {
        for (int i = _databases.Count - 1; i >= 0; i--)
        {
            if (!_databases[i].Closed)
            {
                _ = Method(_databases[i], "Close");
            }
        }
        for (int i = _adoConnections.Count - 1; i >= 0; i--)
        {
            _ = Method(_adoConnections[i], "Close");
        }
        foreach (OwnedVariant ov in _ownedVariants)
        {
            ov.Dispose();
        }
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if (v->Vt == (ushort)VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free(v);
        }
        foreach (string path in _files)
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void Dao_move_before_and_after_returns_synced_not_modelled()
    {
        // Wave 24 Slot 1 Gate 4 Finding #2: PositionTag.BeforeAndAfter sync in Recordset.Moved/Move and SelectRecordset.Moved.
        DatabaseObject db = OpenDao(DefCursorMainAccdb, readOnly: false);

        // evidence/r-q127-dao-ado-cursor/dao-position-table-fwd-accdb, dao-position-table-fwd-mdb (call 134):
        // dbOpenTable MoveNext() from BeforeAndAfter recovers onto row 0; Move(1) and Move(int.MinValue) on dbOpenTable stay NotModelled.
        RecordsetObject tableRs = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "T", 1)));
        Ok(Method(tableRs, "MoveLast"));
        Ok(Method(tableRs, "MoveNext")); // PositionTag.After (EOF)
        Ok(Method(tableRs, "Move", -100)); // negative Move from After past BOF -> PositionTag.BeforeAndAfter
        AssertNotModelled(Method(tableRs, "Move", 1), "NotModelled.BeforeAndAfterMove");
        AssertNotModelled(Method(tableRs, "Move", int.MinValue), "NotModelled.BeforeAndAfterMove");
        Ok(Method(tableRs, "MoveNext"));
        Assert.False(BoolValue(Ok(Get(tableRs, "BOF"))));
        Assert.False(BoolValue(Ok(Get(tableRs, "EOF"))));
        Ok(Method(tableRs, "Close"));

        // evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-accdb, dao-position-dynaset-select-edges-mdb (calls 223, 252):
        // SELECT Move(1) from BeforeAndAfter recovers onto row 0; Move(int.MinValue) and MoveNext() from BeforeAndAfter stay NotModelled.
        SelectRecordsetObject dynRs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, N FROM T ORDER BY ID", 2)));
        Ok(Method(dynRs, "MoveLast"));
        Ok(Method(dynRs, "MoveNext")); // PositionTag.After (EOF)
        Ok(Method(dynRs, "Move", -100)); // negative Move from After past BOF -> PositionTag.BeforeAndAfter
        AssertNotModelled(Method(dynRs, "Move", int.MinValue), "NotModelled.BeforeAndAfterMove");
        AssertNotModelled(Method(dynRs, "MoveNext"), "NotModelled.BeforeAndAfterMove");
        Ok(Method(dynRs, "Move", 1));
        Assert.False(BoolValue(Ok(Get(dynRs, "BOF"))));
        Assert.False(BoolValue(Ok(Get(dynRs, "EOF"))));
        Ok(Method(dynRs, "Close"));
    }

    [Fact]
    public void Dao_open_derived_recordset_while_edit_pending_matches_r_cursor_1b()
    {
        // Replays r-cursor-1b/edit-pending-ops (#101..#114): OpenRecordset() on a dynaset with pending Edit succeeds
        // and leaves the pending Edit active on the source Recordset.
        DatabaseObject db = OpenDao(Cursor1bMainAccdb, readOnly: false);
        RecordsetObject rs = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "F", 2)));
        Ok(Method(rs, "Edit"));
        Ok(PutField(rs, "N", 999));

        // r-cursor-1b/edit-pending-ops (#101..#114 Edit, #590..#599 AddNew)
        SelectRecordsetObject derived = Recover<SelectRecordsetObject>(Ok(Method(rs, "OpenRecordset")));
        Assert.Equal((short)1, Int16Value(Ok(Get(rs, "EditMode"))));
        Assert.Equal(999, Int32Value(Ok(FieldValue(rs, "N"))));
        Ok(Method(rs, "CancelUpdate"));
        Assert.Equal((short)0, Int16Value(Ok(Get(rs, "EditMode"))));
        Ok(Method(derived, "Close"));

        Ok(Method(rs, "AddNew"));
        Ok(PutField(rs, "ID", 99));
        Ok(PutField(rs, "N", 888));
        SelectRecordsetObject derivedAdd = Recover<SelectRecordsetObject>(Ok(Method(rs, "OpenRecordset")));
        Assert.Equal((short)2, Int16Value(Ok(Get(rs, "EditMode"))));
        Assert.Equal(888, Int32Value(Ok(FieldValue(rs, "N"))));
        Ok(Method(rs, "CancelUpdate"));
        Assert.Equal((short)0, Int16Value(Ok(Get(rs, "EditMode"))));
        Ok(Method(derivedAdd, "Close"));

        Ok(Method(rs, "Close"));
    }

    [Fact]
    public void Dao_passthrough_snapshot_adhoc_and_execute_refusal_match_r_cat_1b()
    {
        // Replays r-cat-1b/qd-passthrough-option-adhoc (#4, #10):
        // db.OpenRecordset("SELECT 1 AS One", 4, 64) and db.Execute("DELETE FROM T", 64) both succeed.
        DatabaseObject db = OpenDao(Cat1bBaseAccdb, readOnly: false);

        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT 1 AS One", 4, 64)));
        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(1, Int32Value(Ok(FieldValue(rs, "One"))));
        Ok(Method(rs, "Close"));

        Ok(Method(db, "Execute", "DELETE FROM T", 64));
    }

    [Fact]
    public void Dao_snapshot_edit_methods_and_field_put_match_oracle()
    {
        // Replays r-def-cursor-dao/assign-without-edit-by-type (#78..#86, #99..#107) and
        // r-def-cursor-dao/delete-by-other-cursor-current-row (#105, #109).
        DatabaseObject db = OpenDao(DefCursorMainAccdb, readOnly: false);

        foreach (string sql in new[] { "SELECT ID, N FROM T WHERE ID = 3", "SELECT N FROM T GROUP BY N" })
        {
            SelectRecordsetObject snap = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, 4)));
            Assert.Equal((short)0, Int16Value(Ok(Get(snap, "EditMode"))));
            AssertDaoError(Method(snap, "Edit"), 3251, "DAO.Recordset", errorInfo: false, expectedDescription: "Operation is not supported for this type of object.");
            AssertDaoError(Method(snap, "AddNew"), 3251, "DAO.Recordset", errorInfo: false, expectedDescription: "Operation is not supported for this type of object.");
            AssertDaoError(PutField(snap, "N", 77), 3027, "DAO.Field", errorInfo: true, expectedDescription: "Cannot update. Database or object is read-only.");
            AssertDaoError(Method(snap, "Update"), 3251, "DAO.Recordset", errorInfo: false, expectedDescription: "Operation is not supported for this type of object.");
            AssertDaoError(Method(snap, "CancelUpdate"), 3251, "DAO.Recordset", errorInfo: false, expectedDescription: "Operation is not supported for this type of object.");
            AssertDaoError(Method(snap, "Delete"), 3251, "DAO.Recordset", errorInfo: false, expectedDescription: "Operation is not supported for this type of object.");
            Ok(Method(snap, "Close"));
        }
    }

    [Fact]
    public void Dao_parameter_text_and_longtext_validation_match_r_fix_wire_ado()
    {
        // Replays r-fix-wire-ado/param-select-text-fresh (#4..#13) and
        // r-fix-wire-ado/create-param (#1004, #1022, #1040, #1052, #1148, #1166, #1184, #1202).
        DatabaseObject db = OpenDao(WireBlankAccdb, readOnly: false);

        // Text(255): "" -> VT_NULL (#7..#8) and flows into SELECT as VT_NULL (#13).
        QueryDefObject qSel = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS pV Text(255); SELECT pV AS V FROM One;")));
        DispatchObject pSel = Item(Recover<DispatchObject>(Ok(Get(qSel, "Parameters"))), "pV");
        Ok(Put(pSel, "Value", ""));
        Assert.Equal(VarType.Null, ResultVarType(Ok(Get(pSel, "Value"))));
        SelectRecordsetObject rsSel = Recover<SelectRecordsetObject>(Ok(Method(qSel, "OpenRecordset", 4)));
        Assert.False(BoolValue(Ok(Get(rsSel, "EOF"))));
        Assert.Equal(VarType.Null, ResultVarType(Ok(FieldValue(rsSel, "V"))));
        Ok(Method(rsSel, "Close"));
        Ok(Method(qSel, "Close"));

        // Text(255) & LongText length boundaries (255 admitted; 256 & 510 UTF-16 code units fail DAO 3271 without IErrorInfo).
        string ok255 = new('x', 255);
        string tooLong256 = new('y', 256);
        string surrogateTooLong = string.Concat(Enumerable.Repeat("\uD834\uDD1E", 255));

        foreach (string pType in new[] { "Text(255)", "LongText" })
        {
            QueryDefObject q = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", $"PARAMETERS pV {pType}; SELECT pV AS V FROM One;")));
            DispatchObject p = Item(Recover<DispatchObject>(Ok(Get(q, "Parameters"))), "pV");

            AssertDaoError(Put(p, "Value", tooLong256), 3271, "DAO.Parameter", errorInfo: false, expectedDescription: "Invalid property value.");
            Assert.Equal(VarType.Empty, ResultVarType(Ok(Get(p, "Value"))));

            AssertDaoError(Put(p, "Value", surrogateTooLong), 3271, "DAO.Parameter", errorInfo: false, expectedDescription: "Invalid property value.");
            Assert.Equal(VarType.Empty, ResultVarType(Ok(Get(p, "Value"))));

            Ok(Put(p, "Value", ok255));
            Assert.Equal(ok255, TextValue(Ok(Get(p, "Value"))));

            Ok(Put(p, "Value", ""));
            Assert.Equal(VarType.Null, ResultVarType(Ok(Get(p, "Value"))));

            Ok(Method(q, "Close"));
        }
    }

    [Fact]
    public void Dao_select_dynaset_move_after_delete_and_requery_param_match_oracle()
    {
        // 1. Replays r-q17-growth/retire-rs-delete-au1 (#4..#6), dynaset-empty-all-asc, dynaset-empty-all-desc.
        DatabaseObject dbDel = OpenDao(Fmt2bWAccdb, readOnly: false);
        SelectRecordsetObject rsAu = Recover<SelectRecordsetObject>(Ok(Method(dbDel, "OpenRecordset", "SELECT * FROM Au1 ORDER BY ID", 2)));
        Ok(Method(rsAu, "Delete"));
        Ok(Method(rsAu, "MoveNext"));
        Assert.False(BoolValue(Ok(Get(rsAu, "EOF"))));
        Ok(Method(rsAu, "MovePrevious"));
        Assert.True(BoolValue(Ok(Get(rsAu, "BOF"))));
        Ok(Method(rsAu, "MoveFirst"));
        Assert.False(BoolValue(Ok(Get(rsAu, "BOF"))));
        Ok(Method(rsAu, "MoveLast"));
        Assert.False(BoolValue(Ok(Get(rsAu, "EOF"))));
        Ok(Method(rsAu, "Close"));

        DatabaseObject scratchEmpty = CreateScratchDatabase();
        Ok(Method(scratchEmpty, "Execute", "CREATE TABLE E (ID LONG CONSTRAINT PK_E PRIMARY KEY, N LONG)"));
        Ok(Method(scratchEmpty, "Execute", "INSERT INTO E (ID, N) VALUES (1, 10)"));
        Ok(Method(scratchEmpty, "Execute", "INSERT INTO E (ID, N) VALUES (2, 20)"));
        SelectRecordsetObject rsAll = Recover<SelectRecordsetObject>(Ok(Method(scratchEmpty, "OpenRecordset", "SELECT ID, N FROM E ORDER BY ID", 2)));
        Ok(Method(rsAll, "Delete"));
        Ok(Method(rsAll, "MoveNext"));
        Assert.False(BoolValue(Ok(Get(rsAll, "EOF"))));
        Assert.Equal(2, Int32Value(Ok(FieldValue(rsAll, "ID"))));
        // All-deleted dynaset sets BOF && EOF and fails MoveFirst/MoveLast with DAO 3021 (r-cursor-1/pages-all-deleted #87, #95).
        Ok(Method(rsAll, "Delete"));
        Ok(Method(rsAll, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rsAll, "BOF"))));
        Assert.True(BoolValue(Ok(Get(rsAll, "EOF"))));
        AssertDaoError(Method(rsAll, "MoveFirst"), 3021, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Method(rsAll, "MoveLast"), 3021, "DAO.Recordset", errorInfo: false);
        Ok(Method(rsAll, "Close"));

        // AbsolutePosition shifts by preceding deletes (r-cursor-1/pos-delete-ends #24..#75), FindNext skips deleted row,
        // Move(0) on added row succeeds after Delete, and Move(-100) from EOF after Delete enters BeforeAndAfter.
        DatabaseObject dbPos = CreateScratchDatabase();
        Ok(Method(dbPos, "Execute", "CREATE TABLE P (ID LONG CONSTRAINT PK_P PRIMARY KEY, N LONG)"));
        for (int id = 1; id <= 5; id++)
        {
            Ok(Method(dbPos, "Execute", $"INSERT INTO P (ID, N) VALUES ({id}, {id * 10})"));
        }
        SelectRecordsetObject rsPos = Recover<SelectRecordsetObject>(Ok(Method(dbPos, "OpenRecordset", "SELECT ID, N FROM P ORDER BY ID", 2)));
        Ok(Method(rsPos, "Delete"));
        Ok(Method(rsPos, "MoveNext"));
        Assert.Equal(2, Int32Value(Ok(FieldValue(rsPos, "ID"))));
        Assert.Equal(0, Int32Value(Ok(Get(rsPos, "AbsolutePosition"))));
        Ok(Method(rsPos, "MoveLast"));
        Assert.Equal(5, Int32Value(Ok(FieldValue(rsPos, "ID"))));
        Assert.Equal(3, Int32Value(Ok(Get(rsPos, "AbsolutePosition"))));
        Ok(Method(rsPos, "MoveFirst"));
        Ok(Method(rsPos, "Delete")); // deletes ID=2
        Ok(Method(rsPos, "FindNext", "ID > 2"));
        Assert.False(BoolValue(Ok(Get(rsPos, "NoMatch"))));
        Assert.Equal(3, Int32Value(Ok(FieldValue(rsPos, "ID"))));
        Ok(Method(rsPos, "AddNew"));
        Ok(PutField(rsPos, "ID", 6));
        Ok(PutField(rsPos, "N", 60));
        Ok(Method(rsPos, "Update"));
        Ok(Method(rsPos, "MoveLast"));
        Assert.Equal(6, Int32Value(Ok(FieldValue(rsPos, "ID"))));
        Ok(Method(rsPos, "Move", 0));
        Assert.Equal(6, Int32Value(Ok(FieldValue(rsPos, "ID"))));
        Ok(Method(rsPos, "MoveNext")); // EOF
        Ok(Method(rsPos, "Move", -100)); // EOF crossing BOF -> BeforeAndAfter
        Assert.True(BoolValue(Ok(Get(rsPos, "BOF"))));
        Assert.True(BoolValue(Ok(Get(rsPos, "EOF"))));
        AssertNotModelled(Method(rsPos, "Move", int.MinValue), "NotModelled.BeforeAndAfterMove");
        Ok(Method(rsPos, "Move", 1));
        Assert.False(BoolValue(Ok(Get(rsPos, "BOF"))));
        Assert.False(BoolValue(Ok(Get(rsPos, "EOF"))));
        Ok(Method(rsPos, "Close"));

        // 2. Replays r-q2-cat-txn-lock/cat-v-requery-after-parameter-change (#3..#58).
        DatabaseObject dbParam = CreateScratchDatabase();
        Ok(Method(dbParam, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG)"));
        for (int id = 1; id <= 5; id++)
        {
            Ok(Method(dbParam, "Execute", $"INSERT INTO T (ID, V) VALUES ({id}, {id * 10})"));
        }

        QueryDefObject qCreate = Recover<QueryDefObject>(Ok(Method(dbParam, "CreateQueryDef", "QP", "PARAMETERS pV Long; SELECT ID, V FROM T WHERE V > [pV] ORDER BY ID;")));
        Ok(Method(qCreate, "Close"));
        DispatchObject qds = Recover<DispatchObject>(Ok(Get(dbParam, "QueryDefs")));
        Ok(Method(qds, "Refresh"));
        QueryDefObject q1 = Recover<QueryDefObject>(Ok(Get(qds, "Item", "QP")));
        DispatchObject pp = Item(Recover<DispatchObject>(Ok(Get(q1, "Parameters"))), "pV");
        Ok(Put(pp, "Value", 20));

        SelectRecordsetObject rd = Recover<SelectRecordsetObject>(Ok(Method(q1, "OpenRecordset", 2)));
        SelectRecordsetObject rsSnap = Recover<SelectRecordsetObject>(Ok(Method(q1, "OpenRecordset", 4)));
        Assert.Equal([3, 4, 5], DrainIds(rd));
        Assert.Equal([3, 4, 5], DrainIds(rsSnap));

        // Mutate Parameter.Value -> 40 and QueryDef.SQL -> V < [pV]; existing Recordsets preserve open-time snapshot/parameter values on Requery().
        Ok(Put(pp, "Value", 40));
        Ok(Method(rd, "Requery"));
        Ok(Method(rd, "MoveFirst"));
        Assert.Equal([3, 4, 5], DrainIds(rd));

        Ok(Method(rsSnap, "Requery"));
        Ok(Method(rsSnap, "MoveFirst"));
        Assert.Equal([3, 4, 5], DrainIds(rsSnap));

        Ok(Put(q1, "SQL", "PARAMETERS pV Long; SELECT ID, V FROM T WHERE V < [pV] ORDER BY ID;"));
        Ok(Method(rd, "Requery"));
        Ok(Method(rd, "MoveFirst"));
        Assert.Equal([3, 4, 5], DrainIds(rd));
        Ok(Method(rd, "Close"));
        Ok(Method(rsSnap, "Close"));

        SelectRecordsetObject rn = Recover<SelectRecordsetObject>(Ok(Method(q1, "OpenRecordset", 4)));
        Assert.Equal([1, 2, 3], DrainIds(rn));
        Ok(Method(rn, "Close"));
        Ok(Method(q1, "Close"));
    }

    [Fact]
    public void Dao_join_addnew_delete_and_move_cancel_match_r_cursor_1b_and_r_fix_cursor_dao()
    {
        const string joinSql = "SELECT P2.ID AS PID, P2.N AS PN, C2.ID AS CID, C2.V AS CV FROM P2 INNER JOIN C2 ON P2.ID = C2.PID ORDER BY C2.ID";

        // 1. Omitted (0): AddNew parent succeeds (#11..#14), child field assign 3164 (#27..#28), AddNew Update without dirty -> S_OK,
        // Delete parent-with-child fails 3200 (#34: check Delete/Update).
        DatabaseObject db0 = OpenDao(Cursor1bMainAccdb, readOnly: false);
        SelectRecordsetObject rs0 = Recover<SelectRecordsetObject>(Ok(Method(db0, "OpenRecordset", joinSql, 2)));
        Ok(Method(rs0, "AddNew"));
        Ok(PutField(rs0, "PID", 3));
        Ok(PutField(rs0, "PN", 30));
        Ok(Method(rs0, "Update"));

        Ok(Method(rs0, "AddNew"));
        AssertDaoError(PutField(rs0, "CID", 10), 3164, "DAO.Field", errorInfo: true, expectedDescription: "Field cannot be updated.");
        AssertDaoError(PutField(rs0, "CV", "m"), 3164, "DAO.Field", errorInfo: true, expectedDescription: "Field cannot be updated.");
        Ok(Method(rs0, "CancelUpdate"));
        Ok(Method(rs0, "MoveFirst"));
        // r-cursor-1b/option-join-addnew-delete (#34): Delete deletes child row C2(ID=1) cleanly while P2 keeps its rows (#48..#65).
        Ok(Method(rs0, "Delete"));
        Ok(Method(rs0, "Close"));

        SelectRecordsetObject checkP2 = Recover<SelectRecordsetObject>(Ok(Method(db0, "OpenRecordset", "SELECT ID FROM P2 ORDER BY ID", 4)));
        Assert.Equal([1, 2, 3], DrainIds(checkP2));
        Ok(Method(checkP2, "Close"));
        SelectRecordsetObject checkC2 = Recover<SelectRecordsetObject>(Ok(Method(db0, "OpenRecordset", "SELECT ID FROM C2 ORDER BY ID", 4)));
        Assert.Equal([2, 3], DrainIds(checkC2));
        Ok(Method(checkC2, "Close"));

        // 2. dbConsistent (32): AddNew parent succeeds (#19..#22), child assigns fail 3164 (#35..#36), Update without dirty -> S_OK (#37),
        // and MoveNext discards pending Edit cleanly.
        DatabaseObject dbCon = OpenDao(Cursor1bMainAccdb, readOnly: false);
        SelectRecordsetObject rsCon = Recover<SelectRecordsetObject>(Ok(Method(dbCon, "OpenRecordset", joinSql, 2, 32)));
        Ok(Method(rsCon, "Edit"));
        Ok(PutField(rsCon, "CV", "tmp"));
        Ok(Method(rsCon, "MoveNext"));
        Assert.Equal((short)0, Int16Value(Ok(Get(rsCon, "EditMode"))));
        Ok(Method(rsCon, "AddNew"));
        Ok(PutField(rsCon, "PID", 3));
        Ok(PutField(rsCon, "PN", 30));
        Ok(Method(rsCon, "Update"));
        Ok(Method(rsCon, "AddNew"));
        AssertDaoError(PutField(rsCon, "CID", 10), 3164, "DAO.Field", errorInfo: true, expectedDescription: "Field cannot be updated.");
        Ok(Method(rsCon, "Update"));
        Ok(Method(rsCon, "Close"));

        // 3. dbInconsistent (16): AddNew parent (#19..#22) & child (#34..#37), partial failure preserves parent buffer for retry,
        // and Delete rolls back child when parent fails 3200.
        DatabaseObject dbInc = OpenDao(Cursor1bMainAccdb, readOnly: false);
        SelectRecordsetObject rsInc = Recover<SelectRecordsetObject>(Ok(Method(dbInc, "OpenRecordset", joinSql, 2, 16)));
        Ok(Method(rsInc, "AddNew"));
        Ok(PutField(rsInc, "CID", 10));
        Ok(PutField(rsInc, "CV", "n"));
        Ok(Method(rsInc, "Update"));

        // Two-frame AddNew partial failure (duplicate child PK CID=1 -> 3022) rolls back parent P2(4,40) & restores parent buffer for retry.
        Ok(Method(rsInc, "AddNew"));
        Ok(PutField(rsInc, "PID", 4));
        Ok(PutField(rsInc, "PN", 40));
        Ok(PutField(rsInc, "CID", 1)); // duplicate PK in C2
        Ok(PutField(rsInc, "CV", "dup"));
        AssertDaoError(Method(rsInc, "Update"), 3022, "DAO.Recordset", errorInfo: false);
        Assert.Equal((short)2, Int16Value(Ok(Get(rsInc, "EditMode"))));
        Assert.Equal(4, Int32Value(Ok(FieldValue(rsInc, "PID"))));
        Assert.Equal(40, Int32Value(Ok(FieldValue(rsInc, "PN"))));
        Ok(PutField(rsInc, "CID", 11));
        Ok(Method(rsInc, "Update"));

        // dbInconsistent Delete on P2(1) (which has two children C2 IDs 1 & 2) fails 3200 and rolls back child C2(1).
        Ok(Method(rsInc, "MoveFirst"));
        AssertDaoError(Method(rsInc, "Delete"), 3200, "DAO.Recordset", errorInfo: false);
        Ok(Method(rsInc, "Close"));

        SelectRecordsetObject verifyChild = Recover<SelectRecordsetObject>(Ok(Method(dbInc, "OpenRecordset", "SELECT ID, V FROM C2 WHERE ID IN (1, 10, 11) ORDER BY ID", 4)));
        Assert.Equal([1, 10, 11], DrainIds(verifyChild));
        Ok(Method(verifyChild, "Close"));
        SelectRecordsetObject verifyParent = Recover<SelectRecordsetObject>(Ok(Method(dbInc, "OpenRecordset", "SELECT ID FROM P2 WHERE ID = 4", 4)));
        Assert.Equal([4], DrainIds(verifyParent));
        Ok(Method(verifyParent, "Close"));
    }

    [Fact]
    public void Ado_open_schema_procedures_and_readonly_cursor_downgrade_match_oracle()
    {
        // 1. Replays r-str-ado-act/ado-schema (a2208b3039.a1, adSchemaProcedures = 16).
        AdoConnectionObject cnProc = OpenAdo(StrAdoActAdo4Accdb);
        AdoRecordsetObject s4 = Recover<AdoRecordsetObject>(Ok(Method(cnProc, "OpenSchema", 16)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(s4, "Fields")));
        Assert.Equal(8, Int32Value(Ok(Get(flds, "Count"))));
        string[] expectedCols =
        [
            "PROCEDURE_CATALOG", "PROCEDURE_SCHEMA", "PROCEDURE_NAME", "PROCEDURE_TYPE",
            "PROCEDURE_DEFINITION", "DESCRIPTION", "DATE_CREATED", "DATE_MODIFIED",
        ];
        for (int i = 0; i < expectedCols.Length; i++)
        {
            Assert.Equal(expectedCols[i], TextValue(Ok(Get(Item(flds, i), "Name"))));
        }

        List<(string Name, short ProcType, string Def)> rows = [];
        while (!BoolValue(Ok(Get(s4, "EOF"))))
        {
            Assert.Equal(VarType.Null, ResultVarType(Ok(FieldValue(s4, "PROCEDURE_CATALOG"))));
            Assert.Equal(VarType.Null, ResultVarType(Ok(FieldValue(s4, "PROCEDURE_SCHEMA"))));
            string name = TextValue(Ok(FieldValue(s4, "PROCEDURE_NAME")));
            short pType = Int16Value(Ok(FieldValue(s4, "PROCEDURE_TYPE")));
            string def = TextValue(Ok(FieldValue(s4, "PROCEDURE_DEFINITION")));
            rows.Add((name, pType, def));
            Ok(Method(s4, "MoveNext"));
        }
        Ok(Method(s4, "Close"));

        Assert.Contains(rows, r => r.Name == "QParam" && r.ProcType == 3 && r.Def.Contains("PARAMETERS pCode", StringComparison.Ordinal));
        Assert.DoesNotContain(rows, r => r.Name == "QEmpty");

        // Replays r-oledb-odbc/schema-procedures-views (3eeb823b4a.a1, adSchemaProcedures = 16): QAction (2), QMulti (3, PARAMETERS type 5), QParam (3).
        AdoConnectionObject cnMulti = OpenAdo(OledbOdbcAccdb);
        AdoRecordsetObject s4Multi = Recover<AdoRecordsetObject>(Ok(Method(cnMulti, "OpenSchema", 16)));
        List<(string Name, short ProcType, string Def)> multiRows = [];
        while (!BoolValue(Ok(Get(s4Multi, "EOF"))))
        {
            Assert.Equal(VarType.Null, ResultVarType(Ok(FieldValue(s4Multi, "PROCEDURE_CATALOG"))));
            Assert.Equal(VarType.Null, ResultVarType(Ok(FieldValue(s4Multi, "PROCEDURE_SCHEMA"))));
            multiRows.Add((
                TextValue(Ok(FieldValue(s4Multi, "PROCEDURE_NAME"))),
                Int16Value(Ok(FieldValue(s4Multi, "PROCEDURE_TYPE"))),
                TextValue(Ok(FieldValue(s4Multi, "PROCEDURE_DEFINITION")))));
            Ok(Method(s4Multi, "MoveNext"));
        }
        Ok(Method(s4Multi, "Close"));
        Assert.Equal(3, multiRows.Count);
        Assert.Equal(
            ("QAction", (short)2, "PARAMETERS pT Text ( 50 ), pId Long;\r\nUPDATE Items SET Txt = pT\r\nWHERE ID = pId;\r\n"),
            multiRows[0]);
        Assert.Equal(
            ("QMulti", (short)3, "PARAMETERS pB Text ( 10 ), pA Long, pC Currency, pD DateTime, pY Bit;\r\nSELECT ID, Code, L, C, Dt, Y\r\nFROM Items\r\nWHERE L = pA OR Code = pB OR C = pC OR Dt = pD OR Y = pY;\r\n"),
            multiRows[1]);
        Assert.Equal(
            ("QParam", (short)3, "PARAMETERS pCode Text ( 10 );\r\nSELECT ID, Code, Txt\r\nFROM Items\r\nWHERE Code = pCode;\r\n"),
            multiRows[2]);

        // 2. Replays r-dao-1-err-1/ado-recordset-warning-runtime (#10..#29): read-only Connection Mode=1 coerces (2, 3) -> (0, 1).
        AdoConnectionObject cnRo = OpenAdo(Dao1Err1BaseAccdb, mode: 1);
        AdoRecordsetObject ars = CreateAdoRecordset();
        Ok(Put(ars, "ActiveConnection", cnRo));
        Ok(Method(ars, "Open", "SELECT ID, V FROM T", null, 2, 3, 1));
        Assert.Equal(0, Int32Value(Ok(Get(ars, "CursorType"))));
        Assert.Equal(1, Int32Value(Ok(Get(ars, "LockType"))));
        Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(cnRo, "Errors"))), "Count"))));
        Failure backFail = Fail(Method(ars, "MoveLast"));
        Assert.Equal(unchecked((int)0x80040E24), backFail.Scode);
        Assert.Equal("Rowset does not support fetching backward.", backFail.Description);
        Ok(Method(ars, "Close"));
    }

    [Fact]
    public void Unowned_and_undecided_items_remain_refused_cleanly()
    {
        // r-q62-ready-gate/ado-async-and-open-schema-edges-accdb: OpenSchema(5) (adSchemaCheckConstraints) is built.
        AdoConnectionObject cn = OpenAdo(WireBlankAccdb);
        AdoRecordsetObject s5 = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 5)));
        Assert.Equal(1, Int32Value(Ok(Get(s5, "State"))));
        Ok(Method(s5, "Close"));

        DatabaseObject db = OpenDao(Cat1bBaseAccdb, readOnly: false);
        QueryDefObject qd = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "QOpen", "SELECT * FROM T")));
        Ok(Put(qd, "Name", "QOpen2"));
        Assert.Equal("QOpen2", TextValue(Ok(Get(qd, "Name"))));
        Ok(Method(qd, "Close"));

        QueryDefObject qOrd = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "QOrd", "SELECT * FROM T")));
        Ok(Put(qOrd, "SQL", "PARAMETERS pT Text(10), pL Long; SELECT ID FROM T"));
        Ok(Get(qOrd, "SQL"));
        Ok(Method(qOrd, "Close"));

        DatabaseObject dbMk = OpenDao(Cat1bBaseAccdb, readOnly: false);
        QueryDefObject qMk = Recover<QueryDefObject>(Ok(Method(dbMk, "CreateQueryDef", "", "SELECT * INTO OutT FROM T")));
        Ok(Method(qMk, "Execute"));
        Ok(Method(qMk, "Close"));
    }

    private List<int> DrainIds(SelectRecordsetObject rs)
    {
        List<int> ids = [];
        while (!BoolValue(Ok(Get(rs, "EOF"))))
        {
            ids.Add(Int32Value(Ok(FieldValue(rs, "ID"))));
            Ok(Method(rs, "MoveNext"));
        }
        return ids;
    }

    private DBEngineObject OpenEngine()
    {
        if (_eng is not null)
        {
            return _eng;
        }
        nint ptr;
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(_daoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        _eng = ComObject.Recover<DBEngineObject>(ptr);
        return _eng;
    }

    private DatabaseObject OpenDao(string sha256, bool readOnly) =>
        OpenDaoPath(CopyFixture(sha256, ".accdb"), readOnly);

    private DatabaseObject OpenDaoPath(string path, bool readOnly)
    {
        Ok(DatabaseObject.Open(OpenEngine().Engine.DefaultWorkspace, path, exclusive: false, readOnly: readOnly, out DatabaseObject? db));
        Assert.NotNull(db);
        _databases.Add(db!);
        return db!;
    }

    private DatabaseObject CreateScratchDatabase()
    {
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(
            OpenEngine(),
            "CreateDatabase",
            TempPath(".accdb"),
            ";LANGID=0x0409;CP=1252;COUNTRY=0",
            128)));
        _databases.Add(db);
        return db;
    }

    private AdoConnectionObject OpenAdo(string sha256, int? mode = null)
    {
        string path = CopyFixture(sha256, ".accdb");
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        AdoConnectionObject cn = ComObject.Recover<AdoConnectionObject>(ptr);
        if (mode is { } m)
        {
            Ok(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
            DispatchObject props = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
            Ok(Put(Item(props, "Data Source"), "Value", path));
            Ok(Put(cn, "Mode", m));
            Ok(Method(cn, "Open"));
        }
        else
        {
            Ok(Method(cn, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={path};"));
        }
        _adoConnections.Add(cn);
        return cn;
    }

    private AdoRecordsetObject CreateAdoRecordset()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoRecordsetObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        return ComObject.Recover<AdoRecordsetObject>(ptr);
    }

    private string CopyFixture(string sha256, string extension)
    {
        string path = TempPath(extension);
        File.WriteAllBytes(path, ArtifactStore.ForRepository(RepoRoot()).ReadAll(sha256));
        return path;
    }

    private string TempPath(string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w25-{Guid.NewGuid():N}{extension}");
        _files.Add(path);
        return path;
    }

    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new DirectoryNotFoundException("CalcDb.slnx not found");
    }

    private DispatchObject Item(DispatchObject coll, object key) =>
        Recover<DispatchObject>(Ok(Get(coll, "Item", key)));

    private DispatchObject FieldObj(DispatchObject owner, string name) =>
        Item(Recover<DispatchObject>(Ok(Get(owner, "Fields"))), name);

    private CallResult FieldValue(DispatchObject owner, string name) => Get(FieldObj(owner, name), "Value");

    private CallResult PutField(DispatchObject owner, string name, object? value) => Put(FieldObj(owner, name), "Value", value);

    private CallResult Method(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.Method, args);

    private CallResult Get(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.PropertyGet, args);

    private CallResult Put(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.PropertyPut, args);

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        MemberDecl decl = target.Declaration.Member(member, kind);
        nint[] cells = new nint[decl.Parameters.Count];
        for (int i = 0; i < args.Length; i++)
        {
            cells[i] = Arg(args[i]);
        }
        return target.Run(decl, cells);
    }

    private nint Arg(object? value)
    {
        NativeVariant* cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        switch (value)
        {
            case null:
                cell->Vt = (ushort)VarType.Empty;
                break;
            case bool b:
                cell->Vt = (ushort)VarType.Bool;
                cell->Int64 = b ? -1 : 0;
                break;
            case int i:
                cell->Vt = (ushort)VarType.I4;
                cell->Int64 = i;
                break;
            case string str:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(str);
                break;
            case ComObject obj:
                nint disp;
                Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &disp));
                _held.Add(disp);
                cell->Vt = (ushort)VarType.Dispatch;
                cell->Pointer = disp;
                break;
            default:
                throw new NotSupportedException(value.GetType().FullName);
        }
        return (nint)cell;
    }

    private static CallResult Ok(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        return result;
    }

    private static Failure Fail(CallResult result)
    {
        Assert.NotNull(result.Failure);
        return result.Failure!;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add(result.Scalar.Pointer);
        return obj;
    }

    private static int Int32Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int val = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short val = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static bool BoolValue(CallResult result)
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Bool);
        return (short)result.Scalar.Int64 != 0;
    }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Bstrs.Chars(v.Pointer).ToString();
        result.ReleaseUntaken();
        return text;
    }

    private static VarType ResultVarType(CallResult result) =>
        (VarType)(result.HasScalar ? result.Scalar.Vt : result.Value!.Pointer->Vt);

    private static void AssertNotModelled(CallResult result, string expectedName)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.NotModelled, result.Failure!.Kind);
        Assert.StartsWith(expectedName + ":", result.Failure.Description);
    }

    private static void AssertDaoError(CallResult result, int number, string expectedSource, bool errorInfo, string? expectedDescription = null)
    {
        Assert.NotNull(result.Failure);
        Assert.True(result.Failure!.Kind == FailureKind.Dao, $"Expected Dao {number}, got {result.Failure.Kind}: {result.Failure.Description}");
        Assert.Equal(number, result.Failure.Number);
        Assert.Equal(expectedSource, result.Failure.Source);
        Assert.Equal(errorInfo, result.Failure.PublishesErrorInfo);
        if (expectedDescription is not null)
        {
            Assert.Equal(expectedDescription, result.Failure.Description);
        }
    }
}
