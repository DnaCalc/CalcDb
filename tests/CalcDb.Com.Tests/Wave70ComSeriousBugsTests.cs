using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoFieldObject = CalcDb.Com.Ado.AdoFieldObject;
using AdoFieldsObject = CalcDb.Com.Ado.AdoFieldsObject;
using AdoPersistence = CalcDb.Com.Ado.AdoPersistence;
using AdoAdtgCodec = CalcDb.Com.Ado.AdoAdtgCodec;
using AdoOpenSession = CalcDb.Com.Ado.AdoOpenSession;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using AdoStreamObject = CalcDb.Com.Ado.StreamObject;
using AdoxCatalogObject = CalcDb.Com.Ado.AdoxCatalogObject;
using AdoxColumnObject = CalcDb.Com.Ado.AdoxColumnObject;
using AdoxColumnsObject = CalcDb.Com.Ado.AdoxColumnsObject;
using AdoxTableObject = CalcDb.Com.Ado.AdoxTableObject;
using AdoxTablesObject = CalcDb.Com.Ado.AdoxTablesObject;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using DaoRecordsetObject = CalcDb.Com.Dao.RecordsetObject;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 70 managed regression tests covering COM serious bugs BUG-REV-073, BUG-REV-074,
/// BUG-REV-076, BUG-REV-077, BUG-REV-079, BUG-REV-080, BUG-REV-082, BUG-REV-083,
/// BUG-REV-085, BUG-REV-086, BUG-REV-094, BUG-REV-095, BUG-REV-096, BUG-REV-100, and BUG-SMP-103.
/// </summary>
[Collection(AdoAsyncHooksSuite.Name)]
public sealed unsafe class Wave70ComSeriousBugsTests : ComManagedTestBase
{
    private const string MvTextFixture = "2233efae95e2757c5009cbf3df66b9232d3440de6b5176e0ec4ed8ff730d81ba";

    private AdoxCatalogObject CreateAdoxCatalog()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        return (AdoxCatalogObject)Recover<DispatchObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
    }

    private DispatchObject CreateAdoxTable()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxTableObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        return Recover<DispatchObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
    }

    private AdoStreamObject CreateAdoStream()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoStreamObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        return (AdoStreamObject)Recover<DispatchObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
    }

    private static byte[] BytesValueOf(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Array | VarType.UI1, (VarType)v.Vt);
        if (v.Pointer == 0)
        {
            result.ReleaseUntaken();
            return [];
        }
        (int Lower, int Count)[] shape = SafeArrays.Shape(v.Pointer);
        Assert.Single(shape);
        byte[] bytes = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, shape[0].Lower), shape[0].Count).ToArray();
        result.ReleaseUntaken();
        return bytes;
    }

    // -------------------------------------------------------------------------
    // 1. BUG-REV-073: AdoFields / AdoField refcount cycle leak & dangling _recordset
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev073_AdoFieldsAndFieldBreakRefcountCycleAndPreventDanglingRecordset()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20))", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (1, 'alpha')", DbVersion120));
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        (WeakReference<AdoFieldsObject> fieldsRef, WeakReference<AdoFieldObject> fieldRef) =
            ExerciseUnclosedRecordsetFieldsCycle(cn);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(fieldsRef.TryGetTarget(out _));
        Assert.False(fieldRef.TryGetTarget(out _));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private (WeakReference<AdoFieldsObject> Fields, WeakReference<AdoFieldObject> Field)
        ExerciseUnclosedRecordsetFieldsCycle(AdoConnectionObject cn)
    {
        nint rsPtr;
        Assert.Equal(HResults.S_OK, AdoRecordsetObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &rsPtr));
        AdoRecordsetObject rs = ComObject.Recover<AdoRecordsetObject>(rsPtr);
        Ok(Method(rs, "Open", "SELECT ID, V FROM T", cn, 1, 3, 1));

        CallResult fieldsRes = Ok(Get(rs, "Fields"));
        nint fieldsPtr = fieldsRes.Scalar.Pointer;
        AdoFieldsObject fields = ComObject.Recover<AdoFieldsObject>(fieldsPtr);
        var fieldsWeak = new WeakReference<AdoFieldsObject>(fields);

        CallResult fieldRes = Ok(Get(fields, "Item", "V"));
        nint fieldPtr = fieldRes.Scalar.Pointer;
        AdoFieldObject field = ComObject.Recover<AdoFieldObject>(fieldPtr);
        var fieldWeak = new WeakReference<AdoFieldObject>(field);

        Assert.Equal("alpha", TextValue(Ok(Get(field, "Value"))));

        // Final-release the unclosed Recordset while Fields and Field wrappers remain held.
        Assert.Equal(0, Marshal.Release(rsPtr));

        // Held wrappers must fail cleanly / reflect detached state instead of touching released _recordset.
        Assert.Equal(0, Int32Value(Ok(Get(fields, "Count"))));
        Assert.Equal(unchecked((int)0x800A0CC1), Fail(Get(fields, "Item", 0)).Scode);
        Assert.Equal(unchecked((int)0x800A0D5C), Fail(Get(field, "Value")).Scode);
        Assert.Equal(unchecked((int)0x800A0D5C), Fail(Get(field, "ActualSize")).Scode);
        Assert.Equal(unchecked((int)0x800A0D5C), Fail(Get(field, "OriginalValue")).Scode);
        Assert.Equal(unchecked((int)0x800A0D5C), Fail(Get(field, "UnderlyingValue")).Scode);

        // Releasing Field then Fields without rs.Close() must break the cycle cleanly (0 residual refcounts).
        Assert.Equal(0, Marshal.Release(fieldPtr));
        Assert.Equal(0, Marshal.Release(fieldsPtr));
        return (fieldsWeak, fieldWeak);
    }

    // -------------------------------------------------------------------------
    // 2. BUG-REV-094: AdoOpenSession holds ClientBatchRowSource semantics across DDL / RefreshFromDisk
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev094_AdoSchemaPublishedAndRefreshFromDiskHoldClientCursorSemantics()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20))", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (1, 'one')", DbVersion120));
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn1 = OpenAceConnection(dbPath, mode: 3);
        AdoConnectionObject cn2 = OpenAceConnection(dbPath, mode: 3);

        // Open a ClientBatchRowSource (CursorLocation = 3, adOpenStatic = 3, adLockBatchOptimistic = 4) on T.
        AdoRecordsetObject rsClient = CreateAdoRecordset();
        Ok(Put(rsClient, "CursorLocation", 3));
        Ok(Method(rsClient, "Open", "SELECT ID, V FROM T", cn1, 3, 4, 1));
        Assert.True(rsClient.HoldsSemanticsForTable("T"));
        Assert.True(cn1.OpenSession!.IsTableHeldByOpenRecordset("T"));
        Assert.False(cn1.OpenSession!.IsTableInUse("T"));

        // External DDL on cn2 + RefreshFromDisk on cn1 holds rsClient's TableEditContext semantics!
        Ok(Method(cn2, "Execute", "CREATE TABLE OtherTbl (ID LONG CONSTRAINT PK_Other PRIMARY KEY)", Missing(), 129));
        Assert.Null(cn1.OpenSession!.RefreshFromDisk());
        AdoRecordsetObject probeOther = CreateAdoRecordset();
        Ok(Method(probeOther, "Open", "SELECT ID FROM OtherTbl", cn1, 0, 1, 1));
        Ok(Method(probeOther, "Close"));
        Assert.True(cn1.OpenSession!.IsTableHeldByOpenRecordset("T"));

        // Local DDL on a connection holding a client cursor -> SqlSchemaPublished preserves rsClient's TableEditContext!
        Ok(Method(cn2, "Close"));
        AdoConnectionObject cnLocal = OpenAceConnection(dbPath, mode: 3);
        AdoRecordsetObject rsLocalClient = CreateAdoRecordset();
        Ok(Put(rsLocalClient, "CursorLocation", 3));
        Ok(Method(rsLocalClient, "Open", "SELECT ID, V FROM T", cnLocal, 3, 4, 1));
        Ok(Method(cnLocal, "Execute", "CREATE TABLE AnotherTbl (ID LONG CONSTRAINT PK_Another PRIMARY KEY)", Missing(), 129));
        Assert.True(cnLocal.OpenSession!.IsTableHeldByOpenRecordset("T"));
        Ok(Method(rsLocalClient, "Close"));

        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rsClient, "Fields")));
        Ok(Put(Item(flds, "V"), "Value", "updated-one"));
        Ok(Method(rsClient, "UpdateBatch", 3));

        // Verify roundtrip from fresh connection after client UpdateBatch.
        AdoConnectionObject cnVerify = OpenAceConnection(dbPath, mode: 3);
        AdoRecordsetObject verify = CreateAdoRecordset();
        Ok(Method(verify, "Open", "SELECT V FROM T WHERE ID = 1", cnVerify, 0, 1, 1));
        Assert.Equal("updated-one", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(verify, "Fields"))), "V"), "Value"))));
        Ok(Method(verify, "Close"));
        Ok(Method(rsClient, "Close"));
    }

    // -------------------------------------------------------------------------
    // 3. BUG-REV-096: DAO ComplexChildRecordset uses BeginTrans overlay & holds flat table
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev096_DaoComplexChildRecordsetUsesTransactionOverlayAndHoldsFlatTable()
    {
        string dbPath = CopyFixture(MvTextFixture, ".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);

        // Begin transaction on default workspace and read child complex recordset while transaction overlay is active.
        Ok(Method(eng, "BeginTrans"));
        DaoRecordsetObject rsParent = Recover<DaoRecordsetObject>(Ok(Method(db, "OpenRecordset", "T", DbOpenTable)));
        Ok(Method(rsParent, "MoveFirst"));
        ComplexChildRecordsetObject child = Recover<ComplexChildRecordsetObject>(
            Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rsParent, "Fields"))), "Tags"), "Value")));

        Assert.False(string.IsNullOrEmpty(child.FlatTableName));
        Assert.Equal(TableHold.Locked, db.Hold(child.FlatTableName));

        // Child rows are readable inside active transaction overlay.
        int tagCount = 0;
        while (!BoolValue(Ok(Get(child, "EOF"))))
        {
            tagCount++;
            Ok(Method(child, "MoveNext"));
        }
        Assert.True(tagCount >= 1);

        // Attempting to drop the underlying complex flat table while child is open must fail (table locked).
        Failure dropFlatFail = Fail(Method(db, "Execute", $"DROP TABLE [{child.FlatTableName}]", DbVersion120));
        Assert.NotEqual(0, dropFlatFail.Scode);

        Ok(Method(child, "Close"));
        Assert.Equal(TableHold.None, db.Hold(child.FlatTableName));
        Ok(Method(rsParent, "Close"));
        Ok(Method(eng, "Rollback"));
    }

    // -------------------------------------------------------------------------
    // 4. BUG-REV-086: GetPageCount overflow, AbsolutePage at EOF (-1), deleted guard, OnFinalRelease no-throw
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev086_PageCountOverflow_AbsolutePageAtEof_DeletedCurrentPreserved_AndFinalReleaseNoThrow()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20))", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (1, 'a')", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (2, 'b')", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (3, 'c')", DbVersion120));
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", 3));
        Ok(Method(rs, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 3, 4, 1));

        // Large PageSize must not overflow 32-bit signed arithmetic in PageCount or AbsolutePage.
        Ok(Put(rs, "PageSize", int.MaxValue - 1));
        Assert.Equal(1, Int32Value(Ok(Get(rs, "PageCount"))));
        Ok(Put(rs, "AbsolutePage", 2));
        Assert.True(BoolValue(Ok(Get(rs, "EOF"))));

        // Reset PageSize = 2 and test AbsolutePage when positioned at EOF (-3) and off-view (_position == -1 -> -1).
        Ok(Put(rs, "PageSize", 2));
        Ok(Method(rs, "MoveLast"));
        Ok(Method(rs, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(-3, Int32Value(Ok(Get(rs, "AbsolutePage"))));
        Ok(Put(rs, "Filter", "ID = 1"));
        Ok(Method(rs, "AddNew"));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "ID"), "Value", 99));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "V"), "Value", "offview"));
        Ok(Method(rs, "Update")); // filter mismatch leaves _position == -1 without EOF/BOF
        Assert.Equal(-1, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
        Assert.Equal(-1, Int32Value(Ok(Get(rs, "AbsolutePage"))));
        Ok(Put(rs, "Filter", 0));

        // Delete current row: invalid PutAbsolutePage / PutAbsolutePosition must fail WITHOUT calling ConsumeDeletedCurrent!
        Ok(Method(rs, "MoveFirst"));
        Ok(Method(rs, "Delete", 1));
        Failure badAbsPage = Fail(Put(rs, "AbsolutePage", 0));
        Assert.Equal(unchecked((int)0x800A0BB9), badAbsPage.Scode);
        Failure badAbsPos = Fail(Put(rs, "AbsolutePosition", 0));
        Assert.Equal(unchecked((int)0x800A0BB9), badAbsPos.Scode);

        // Current row deleted state is STILL intact (reading Field.Value still raises 0x80040E23 on ClientBatch, not silent row 1).
        DispatchObject fId = Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "ID");
        Assert.Equal(unchecked((int)0x80040E23), Fail(Get(fId, "Value")).Scode);
        Ok(Method(rs, "Close"));

        // OnFinalRelease with faulted AsyncExecuteOperation must not throw across COM ABI.
        AdoOpenSession session = cn.OpenSession!;
        var selectContext = new AdoSelectContext(IsMdb: false, AdoSelectRoute.RecordsetOpenSql, CursorLocation: 2, CursorType: 0, LockType: 1);
        using var cts = new CancellationTokenSource();
        var op = new AdoRecordsetObject.AsyncExecuteOperation(cn, session, selectContext, [], cts)
        {
            OpenedFromOpen = true,
            Task = Task.FromException<AdoRecordsetObject.AsyncExecuteOutcome>(new InvalidOperationException("faulted async task"))
        };
        AdoRecordsetObject faultRs = AdoRecordsetObject.CreatePendingForAsyncExecute(cn, "SELECT 1", op);
        cn.EnterAsyncRecordset(op);
        op.MarkConnectionEntered();
        nint pendingComPtr;
        Assert.Equal(HResults.S_OK, faultRs.QueryInterface(NativeRoute.IidIDispatch, &pendingComPtr));
        Assert.Equal(1, Marshal.Release(pendingComPtr)); // drop QI ref; initial ref = 1 remains
        Assert.Equal(0, Marshal.Release(pendingComPtr)); // drop final ref -> OnFinalRelease must not throw across ABI
        cn.LeaveAsyncRecordset(op);
    }

    // -------------------------------------------------------------------------
    // 5. BUG-REV-085: SelectRowSource backward Find / miss & ClientBatch ReadFieldActualSize
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev085_SelectFindBackwardAndMiss_And_ClientReadFieldActualSizePreservesDeletedAndCancelAdd()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20))", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (1, 'one')", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (2, 'two')", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (3, 'three')", DbVersion120));
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);

        // (a) Server keyset SelectRowSource where KnownCount == -1 prior to Find:
        //     Start at first row, forward Find misses -> EOF; reopen and Find last, then backward Find -> ID = 1!
        AdoRecordsetObject rsSel = CreateAdoRecordset();
        Ok(Put(rsSel, "CursorLocation", 2));
        Ok(Method(rsSel, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 1, 3, 1));
        DispatchObject selId = Item(Recover<DispatchObject>(Ok(Get(rsSel, "Fields"))), "ID");

        Ok(Method(rsSel, "Find", "ID = 3", 0, 1));
        Assert.False(BoolValue(Ok(Get(rsSel, "EOF"))));
        Assert.Equal(3, Int32Value(Ok(Get(selId, "Value"))));

        // Backward Find (adSearchBackward = -1) before any full scan
        AdoRecordsetObject rsBack = CreateAdoRecordset();
        Ok(Put(rsBack, "CursorLocation", 2));
        Ok(Method(rsBack, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 1, 3, 1));
        Ok(Method(rsBack, "MoveNext")); // ID = 2
        Ok(Method(rsBack, "MoveNext")); // ID = 3 (KnownCount still -1)
        Ok(Method(rsBack, "Find", "ID = 1", 0, -1));
        Assert.False(BoolValue(Ok(Get(rsBack, "BOF"))));
        Assert.Equal(1, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rsBack, "Fields"))), "ID"), "Value"))));
        Ok(Method(rsBack, "Close"));

        // Miss with forward Find sets EOF = true, AbsolutePosition = adPosEOF (-3)
        Ok(Method(rsSel, "Find", "ID = 999", 0, 1));
        Assert.True(BoolValue(Ok(Get(rsSel, "EOF"))));
        Assert.Equal(-3, Int32Value(Ok(Get(rsSel, "AbsolutePosition"))));
        Ok(Method(rsSel, "Close"));

        // (b) Client batch cursor: ReadFieldActualSize after AddNew/CancelUpdate & Delete(1)
        AdoRecordsetObject rsClient = CreateAdoRecordset();
        Ok(Put(rsClient, "CursorLocation", 3));
        Ok(Method(rsClient, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 3, 4, 1));
        DispatchObject clientV = Item(Recover<DispatchObject>(Ok(Get(rsClient, "Fields"))), "V");

        Ok(Method(rsClient, "AddNew"));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(rsClient, "Fields"))), "ID"), "Value", 4));
        Ok(Put(clientV, "Value", "four"));
        Ok(Method(rsClient, "CancelUpdate"));
        // After AddNew + CancelUpdate, current record is invalid (0x800A0BCD); ActualSize must fail, NOT leak row 0!
        Assert.Equal(unchecked((int)0x800A0BCD), Fail(Get(clientV, "ActualSize")).Scode);

        // Reposition to row 1, Delete(1), read ActualSize -> 0x80040E23 (ClientDeletedRowHandle), then read Value -> STILL 0x80040E23!
        Ok(Method(rsClient, "MoveFirst"));
        Ok(Method(rsClient, "Delete", 1));
        Assert.Equal(unchecked((int)0x80040E23), Fail(Get(clientV, "ActualSize")).Scode);
        Assert.Equal(unchecked((int)0x80040E23), Fail(Get(clientV, "Value")).Scode);
        Ok(Method(rsClient, "Close"));
    }

    // -------------------------------------------------------------------------
    // 6. BUG-REV-095: Client Filter = adFilterFetchedRecords (3) preserves and updates Sort
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev095_ClientFilterAdFilterFetchedRecordsAppliesSort()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20))", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (1, 'a')", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (2, 'b')", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (3, 'c')", DbVersion120));
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", 3));
        Ok(Method(rs, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 3, 4, 1));

        Ok(Put(rs, "Filter", "ID >= 1"));
        Ok(Put(rs, "Sort", "ID DESC"));
        Ok(Put(rs, "Filter", 3)); // adFilterFetchedRecords
        Assert.Equal([3, 2, 1], ReadAdoRows(rs).Select(r => Convert.ToInt32(r["ID"])).ToArray());

        Ok(Put(rs, "Sort", "ID ASC"));
        Ok(Method(rs, "MoveFirst"));
        Assert.Equal([1, 2, 3], ReadAdoRows(rs).Select(r => Convert.ToInt32(r["ID"])).ToArray());
        Ok(Method(rs, "Close"));
    }

    // -------------------------------------------------------------------------
    // 7. BUG-REV-074: KeysetRowSource & ClientBatchRowSource open saved views & error mapping
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev074_KeysetAndClientBatchOpenSavedViews_AndMapMissingTableErrors()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20))", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (1, 'one')", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (2, 'two')", DbVersion120));
        _ = Recover<DispatchObject>(Ok(Method(seed, "CreateQueryDef", "V_Big", "SELECT ID, V FROM T WHERE ID >= 2")));
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);

        // Server Keyset (CursorLocation = 2, adOpenKeyset = 1, adLockOptimistic = 3, adCmdTable = 2) on saved view V_Big
        AdoRecordsetObject rsKeyset = CreateAdoRecordset();
        Ok(Put(rsKeyset, "CursorLocation", 2));
        Ok(Method(rsKeyset, "Open", "V_Big", cn, 1, 3, 2));
        var keyRows = ReadAdoRows(rsKeyset);
        Assert.Single(keyRows);
        Assert.Equal(2, Convert.ToInt32(keyRows[0]["ID"]));
        Ok(Method(rsKeyset, "Close"));

        // Client batch (CursorLocation = 3, adOpenStatic = 3, adLockBatchOptimistic = 4, adCmdTable = 2) on saved view V_Big
        AdoRecordsetObject rsClient = CreateAdoRecordset();
        Ok(Put(rsClient, "CursorLocation", 3));
        Ok(Method(rsClient, "Open", "V_Big", cn, 3, 4, 2));
        var clientRows = ReadAdoRows(rsClient);
        Assert.Single(clientRows);
        Assert.Equal("two", (string?)clientRows[0]["V"]);
        Ok(Method(rsClient, "Close"));

        // Keyset SELECT on missing table maps provider table-not-found error (0x80040E37) with isSelect=true.
        AdoRecordsetObject rsMissing = CreateAdoRecordset();
        Ok(Put(rsMissing, "CursorLocation", 2));
        Failure missingSel = Fail(Method(rsMissing, "Open", "SELECT * FROM DoesNotExistTbl", cn, 1, 3, 1));
        Assert.Equal(unchecked((int)0x80040E37), missingSel.Scode);
    }

    // -------------------------------------------------------------------------
    // 8. BUG-REV-076: PK-less reused-slot conflict guard & ClientBatch complex columns
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev076_ClientBatchPkLessReusedSlotGuardAndComplexColumns()
    {
        // (a) PK-less table slot reuse guard
        string dbPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE NoPk (A LONG, B TEXT(20))", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO NoPk VALUES (1, 'orig')", DbVersion120));
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn1 = OpenAceConnection(dbPath, mode: 3);
        AdoConnectionObject cn2 = OpenAceConnection(dbPath, mode: 3);

        AdoRecordsetObject rsClient = CreateAdoRecordset();
        Ok(Put(rsClient, "CursorLocation", 3));
        Ok(Method(rsClient, "Open", "NoPk", cn1, 3, 4, 2));

        // External connection deletes (1, 'orig') and inserts (1, 'replacement') which can reuse the page slot.
        Ok(Method(cn2, "Execute", "DELETE FROM NoPk WHERE A = 1 AND B = 'orig'", Missing(), 129));
        Ok(Method(cn2, "Execute", "INSERT INTO NoPk VALUES (1, 'replacement')", Missing(), 129));

        // Client attempts to update original row -> must detect conflict/missing row (0x80004005 "Record is deleted.") rather than overwriting (1, 'replacement').
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(rsClient, "Fields"))), "B"), "Value", "stale-edit"));
        Failure conflict = Fail(Method(rsClient, "UpdateBatch", 3));
        Assert.Equal(unchecked((int)0x80004005), conflict.Scode);
        Ok(Method(rsClient, "Close"));

        // Verify (1, 'replacement') is untouched!
        AdoRecordsetObject check = CreateAdoRecordset();
        Ok(Method(check, "Open", "SELECT B FROM NoPk WHERE A = 1", cn2, 0, 1, 1));
        Assert.Equal("replacement", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(check, "Fields"))), "B"), "Value"))));
        Ok(Method(check, "Close"));

        // (b) ClientBatch on MvTextFixture table & SELECT populates ComplexColumnInfo cleanly and refuses complex writes by name.
        string mvPath = CopyFixture(MvTextFixture, ".accdb");
        AdoConnectionObject cnMv = OpenAceConnection(mvPath, mode: 3);
        foreach (string source in new[] { "T", "SELECT ID, Name, Tags FROM T WHERE Name = 'p1'" })
        {
            AdoRecordsetObject rsMv = CreateAdoRecordset();
            Ok(Put(rsMv, "CursorLocation", 3));
            int cmdType = source == "T" ? 2 : 1;
            Ok(Method(rsMv, "Open", source, cnMv, 3, 4, cmdType));
            DispatchObject fTags = Item(Recover<DispatchObject>(Ok(Get(rsMv, "Fields"))), "Tags");
            Assert.Equal("alpha;beta", TextValue(Ok(Get(fTags, "Value"))));
            Failure complexWrite = Fail(Put(fTags, "Value", "gamma"));
            Assert.StartsWith("NotModelled.AdoComplexWrite", complexWrite.Description, StringComparison.Ordinal);
            Ok(Method(rsMv, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // 9. BUG-REV-077: ADTG 0-column, post-row TokenColumnDescriptor, Decimal scale > 28, adVarBinary > 255
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev077_AdtgRejectsZeroColumnsPostRowDescriptorBadDecimalScaleAndLongBinary()
    {
        // (a) 0-column ADTG stream rejected by TryDecode with InvalidSourceFormatMessage
        var zeroColData = new PersistedRecordsetData([], [], null, false);
        byte[] zeroColBytes = AdoAdtgCodec.Encode(zeroColData, out Failure? zeroEncErr);
        Assert.Null(zeroEncErr);
        Assert.False(AdoAdtgCodec.TryDecode(zeroColBytes, out _, out Failure? zeroDecErr));
        Assert.Equal(AdoPersistence.InvalidAdtgStreamMessage, zeroDecErr!.Description);

        // (b) adVarBinary > 255 with DefinedSize <= 255 refused on Encode instead of mod-256 truncation; 255 succeeds.
        PersistedColumn[] binCols = [new PersistedColumn("B", 204, 255, 0, 0, 0x20)];
        using var bin256Row = new PersistedRow(
            ClientRowState.Clean,
            [OwnedVariant.TakeArray(AllocSafeArrayBytesWithLbound(new byte[256], 0), VarType.UI1)],
            [OwnedVariant.TakeArray(AllocSafeArrayBytesWithLbound(new byte[256], 0), VarType.UI1)],
            [false],
            0);
        using var bin256Data = new PersistedRecordsetData(binCols, [bin256Row], null, false);
        _ = AdoAdtgCodec.Encode(bin256Data, out Failure? bin256Err);
        Assert.NotNull(bin256Err);
        Assert.StartsWith("NotModelled.AdoPersistAdtgVarBinaryLength", bin256Err!.Description, StringComparison.Ordinal);

        byte[] bytes255 = Enumerable.Range(0, 255).Select(i => (byte)i).ToArray();
        using var bin255Row = new PersistedRow(
            ClientRowState.Clean,
            [OwnedVariant.TakeArray(AllocSafeArrayBytesWithLbound(bytes255, 0), VarType.UI1)],
            [OwnedVariant.TakeArray(AllocSafeArrayBytesWithLbound(bytes255, 0), VarType.UI1)],
            [false],
            0);
        using var bin255Data = new PersistedRecordsetData(binCols, [bin255Row], null, false);
        byte[] bin255Bytes = AdoAdtgCodec.Encode(bin255Data, out Failure? bin255Err);
        Assert.Null(bin255Err);
        Assert.True(AdoAdtgCodec.TryDecode(bin255Bytes, out PersistedRecordsetData? decoded255, out Failure? dec255Err));
        Assert.Null(dec255Err);
        decoded255!.Dispose();

        // (c) Decimal scale > 28 rejected by TryDecode
        PersistedColumn[] decCols = [new PersistedColumn("D", 131, 19, 18, 2, 0x10)];
        using var decRow = new PersistedRow(
            ClientRowState.Clean,
            [OwnedVariant.FromDecimal(DecimalValue.FromDecimal(1.23m))],
            [OwnedVariant.FromDecimal(DecimalValue.FromDecimal(1.23m))],
            [false],
            0);
        using var decData = new PersistedRecordsetData(decCols, [decRow], null, false);
        byte[] decBytes = AdoAdtgCodec.Encode(decData, out Failure? decEncErr);
        Assert.Null(decEncErr);
        // Layout at end (19-byte OLE DB DB_NUMERIC): [precision=18][scale=2][sign=1][lo64=123][hi32=0][hi2=0][TokenDone=0x0F] -> scale is at Length - 1 - 18.
        byte[] badScaleBytes = (byte[])decBytes.Clone();
        Assert.Equal(2, badScaleBytes[badScaleBytes.Length - 19]);
        Assert.Equal(0x0F, badScaleBytes[^1]);
        badScaleBytes[badScaleBytes.Length - 19] = 29;
        Assert.False(AdoAdtgCodec.TryDecode(badScaleBytes, out _, out Failure? badScaleErr));
        Assert.Equal(AdoPersistence.InvalidAdtgStreamMessage, badScaleErr!.Description);

        // (d) TokenColumnDescriptor (0x06) appearing after TokenUnchangedRow (0x07) rejected
        PersistedColumn[] intCols = [new PersistedColumn("ID", 3, 4, 10, 0, 0x10)];
        using var intRow = new PersistedRow(
            ClientRowState.Clean,
            [OwnedVariant.FromInt32(42)],
            [OwnedVariant.FromInt32(42)],
            [false],
            0);
        using var intData = new PersistedRecordsetData(intCols, [intRow], null, false);
        byte[] validIntAdtg = AdoAdtgCodec.Encode(intData, out Failure? intEncErr);
        Assert.Null(intEncErr);
        // Extract first TokenColumnDescriptor (0x06 <u16 len> ...): scan from header after fixed sections or splice a minimal 0x06 chunk right before trailing 0x0F.
        int colDescIdx = Array.IndexOf(validIntAdtg, (byte)0x06, 200);
        Assert.True(colDescIdx > 0);
        ushort colDescLen = BitConverter.ToUInt16(validIntAdtg, colDescIdx + 1);
        byte[] colDescChunk = validIntAdtg.AsSpan(colDescIdx, 3 + colDescLen).ToArray();
        byte[] lateColBytes = new byte[validIntAdtg.Length + colDescChunk.Length];
        validIntAdtg.AsSpan(0, validIntAdtg.Length - 1).CopyTo(lateColBytes);
        colDescChunk.CopyTo(lateColBytes, validIntAdtg.Length - 1);
        lateColBytes[^1] = 0x0F;
        Assert.False(AdoAdtgCodec.TryDecode(lateColBytes, out _, out Failure? lateColErr));
        Assert.Equal(AdoPersistence.InvalidAdtgStreamMessage, lateColErr!.Description);
    }

    // -------------------------------------------------------------------------
    // 10. BUG-REV-082 & BUG-REV-083: Sticky WHERE no-loop, TableRowSource TrySeek reset,
    //     CancelBatch empty view BOF/EOF, ClientAddNew failure recovery, Faulted Async Execute
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev082_BugRev083_StickyWhereTableTrySeekCancelBatchAddNewFailureAndAsyncFault()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20))", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (1, 'a')", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (2, 'b')", DbVersion120));
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);

        // (a) BUG-REV-082 #1: Post-row-0 sticky WHERE runtime failure stops MemoryRowSource.Materialize immediately (no hang).
        AdoRecordsetObject rsSticky = CreateAdoRecordset();
        Ok(Put(rsSticky, "CursorLocation", 3));
        Failure stickyFail = Fail(Method(rsSticky, "Open", "SELECT ID, V FROM T WHERE 1 / (ID - 2) > -10", cn, 3, 1, 1));
        Assert.NotEqual(0, stickyFail.Scode);

        // (b) BUG-REV-082 #2: TableRowSource.TrySeek resets _currentIndex on EOF and updates _fullyScanned.
        AdoRecordsetObject rsTbl = CreateAdoRecordset();
        Ok(Put(rsTbl, "CursorLocation", 2));
        Ok(Method(rsTbl, "Open", "T", cn, 1, 1, 512)); // adCmdTableDirect with adLockReadOnly=1 (downgraded to forward-capable cursor)
        Ok(Method(rsTbl, "MoveNext")); // ID=2
        Ok(Method(rsTbl, "MoveNext")); // EOF -> TrySeek(2) resets _currentIndex = -1, sets _fullyScanned = true
        Assert.True(BoolValue(Ok(Get(rsTbl, "EOF"))));
        Ok(Method(rsTbl, "MoveFirst")); // Re-seeks cleanly to row 0 (ID=1) instead of skipping first row via stale _currentIndex
        Assert.Equal(1, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rsTbl, "Fields"))), "ID"), "Value"))));
        Ok(Method(rsTbl, "Close"));

        // (c) BUG-REV-083 #1: CancelBatch(adAffectGroup = 2) under Filter = 1 (adFilterPendingRecords) leaves empty view -> BOF = true, EOF = true
        AdoRecordsetObject rsCb = CreateAdoRecordset();
        Ok(Put(rsCb, "CursorLocation", 3));
        Ok(Method(rsCb, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 3, 4, 1));
        Ok(Method(rsCb, "AddNew"));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(rsCb, "Fields"))), "ID"), "Value", 99));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(rsCb, "Fields"))), "V"), "Value", "pending-add"));
        Ok(Method(rsCb, "Update"));
        Ok(Put(rsCb, "Filter", 1)); // adFilterPendingRecords (1 row in view)
        Assert.Equal(1, Int32Value(Ok(Get(rsCb, "RecordCount"))));
        Ok(Method(rsCb, "CancelBatch", 2)); // adAffectGroup -> Purged row dropped, 0 rows in view
        Assert.True(BoolValue(Ok(Get(rsCb, "BOF"))));
        Assert.True(BoolValue(Ok(Get(rsCb, "EOF"))));
        Ok(Put(rsCb, "Filter", 0));
        Assert.Equal(2, Int32Value(Ok(Get(rsCb, "RecordCount"))));

        // (d) BUG-REV-083 #2: ClientAddNew(field, invalidValue) rolls back new row and restores previous position cleanly.
        Ok(Method(rsCb, "MoveLast"));
        int prePos = Int32Value(Ok(Get(rsCb, "AbsolutePosition")));
        Assert.Equal(2, prePos);
        Failure badAddNew = Fail(Method(rsCb, "AddNew", "ID", "not-an-integer"));
        Assert.NotEqual(0, badAddNew.Scode);
        Assert.Equal(2, Int32Value(Ok(Get(rsCb, "RecordCount"))));
        Assert.Equal(2, Int32Value(Ok(Get(rsCb, "AbsolutePosition"))));
        Assert.Equal(2, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rsCb, "Fields"))), "ID"), "Value"))));
        Ok(Method(rsCb, "Close"));

        // (e) BUG-REV-083 #3: Faulted AsyncExecuteOperation cleans up ConnectionObject without wedging State == 5.
        AdoOpenSession session = cn.OpenSession!;
        var selectContext = new AdoSelectContext(IsMdb: false, AdoSelectRoute.RecordsetOpenSql, CursorLocation: 2, CursorType: 0, LockType: 1);
        using var cts = new CancellationTokenSource();
        var faultTcs = new TaskCompletionSource<AdoRecordsetObject.AsyncExecuteOutcome>();
        var op = new AdoRecordsetObject.AsyncExecuteOperation(cn, session, selectContext, [], cts)
        {
            OpenedFromOpen = false,
            Task = faultTcs.Task
        };
        AdoRecordsetObject rsFault = AdoRecordsetObject.CreatePendingForAsyncExecute(cn, "SELECT ID FROM T", op);
        cn.EnterAsyncRecordset(op);
        op.MarkConnectionEntered();
        Assert.Equal(5, Int32Value(Ok(Get(cn, "State")))); // adStateOpen | adStateExecuting (deterministic while task is incomplete)

        faultTcs.SetException(new InvalidOperationException("injected async fault"));
        rsFault.CancelAsyncExecute(out Failure? cancelFaultFail, abort: true);
        Assert.NotNull(cancelFaultFail);
        Assert.Contains("injected async fault", cancelFaultFail!.Description, StringComparison.Ordinal);
        Assert.Equal(1, Int32Value(Ok(Get(cn, "State")))); // Connection cleanly unwedged!

        // Also test direct TryPollAsyncExecute on a faulted AsyncExecuteOperation.
        using var cts2 = new CancellationTokenSource();
        var op2 = new AdoRecordsetObject.AsyncExecuteOperation(cn, session, selectContext, [], cts2)
        {
            OpenedFromOpen = false,
            CompletionRequested = true,
            Task = Task.FromException<AdoRecordsetObject.AsyncExecuteOutcome>(new InvalidOperationException("injected poll fault"))
        };
        AdoRecordsetObject rsFault2 = AdoRecordsetObject.CreatePendingForAsyncExecute(cn, "SELECT ID FROM T", op2);
        cn.EnterAsyncRecordset(op2);
        op2.MarkConnectionEntered();
        bool okPoll = rsFault2.TryPollAsyncExecute(out bool stillExec, out Failure? pollFail);
        Assert.False(okPoll);
        Assert.False(stillExec);
        Assert.NotNull(pollFail);
        Assert.Contains("injected poll fault", pollFail!.Description, StringComparison.Ordinal);
        Assert.Equal(1, Int32Value(Ok(Get(cn, "State")))); // Connection cleanly unwedged!
    }

    // -------------------------------------------------------------------------
    // 11. BUG-REV-079 & BUG-REV-080: ADOX ActiveConnection switch, Tables.Refresh/Delete, Columns guards & validation
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev079_BugRev080_AdoxCacheSwitchRefreshDeleteGuardsAndValidation()
    {
        string db1 = TempPath(".accdb");
        DatabaseObject seed1 = CreateDaoDatabase(db1);
        Ok(Method(seed1, "Execute", "CREATE TABLE T1 (ID LONG CONSTRAINT PK_T1 PRIMARY KEY, V TEXT(20))", DbVersion120));
        _ = Recover<DispatchObject>(Ok(Method(seed1, "CreateQueryDef", "V1", "SELECT ID FROM T1")));
        Ok(Method(seed1, "Close"));

        string db2 = TempPath(".accdb");
        DatabaseObject seed2 = CreateDaoDatabase(db2);
        Ok(Method(seed2, "Execute", "CREATE TABLE T2 (ID LONG CONSTRAINT PK_T2 PRIMARY KEY)", DbVersion120));
        Ok(Method(seed2, "Close"));

        AdoConnectionObject cn1 = OpenAceConnection(db1, mode: 3);
        AdoConnectionObject cn2 = OpenAceConnection(db2, mode: 3);

        AdoxCatalogObject cat = CreateAdoxCatalog();
        Ok(PutRef(cat, "ActiveConnection", cn1));
        DispatchObject tables = Recover<DispatchObject>(Ok(Get(cat, "Tables")));
        Assert.Contains("T1", ReadIndexedNames(tables));

        // Reading Columns on VIEW refuses cleanly by name instead of fabricating fake columns.
        DispatchObject viewTbl = Item(tables, "V1");
        DispatchObject viewCols = Recover<DispatchObject>(Ok(Get(viewTbl, "Columns")));
        Failure viewColsFail = Fail(Get(viewCols, "Count"));
        Assert.StartsWith("NotModelled.AdoxViewColumns", viewColsFail.Description, StringComparison.Ordinal);

        // Live catalog-bound Table.Name= and Columns.Append refuse cleanly by name.
        DispatchObject liveT1 = Item(tables, "T1");
        Assert.StartsWith("NotModelled.AdoxLiveTableRename", Fail(Put(liveT1, "Name", "T1_Renamed")).Description, StringComparison.Ordinal);
        Assert.StartsWith("NotModelled.AdoxLiveColumnsAppend", Fail(Method(Recover<DispatchObject>(Ok(Get(liveT1, "Columns"))), "Append", "Extra", 3)).Description, StringComparison.Ordinal);

        // Tables.Delete respects open Recordset hold (0x80040E40 / ACE 3211, 86a16034a8.a1 seq 226-236) and updates SQL DDL generation!
        AdoRecordsetObject holder = CreateAdoRecordset();
        Ok(Put(holder, "CursorLocation", 2));
        Ok(Method(holder, "Open", "T1", cn1, 1, 3, 2));
        Failure heldDelete = Fail(Method(tables, "Delete", "T1"));
        Assert.Equal(unchecked((int)0x80040E40), heldDelete.Scode);
        Assert.Equal("The database engine could not lock table 'T1' because it is already in use by another person or process.", heldDelete.Description);
        Ok(Method(holder, "Close"));

        // Delete V1 and verify Views eviction + Delete T1 updates SQL DDL generation.
        DispatchObject views = Recover<DispatchObject>(Ok(Get(cat, "Views")));
        Assert.Contains("V1", ReadIndexedNames(views));
        Ok(Method(tables, "Delete", "V1"));
        Assert.DoesNotContain("V1", ReadIndexedNames(views));

        Ok(Method(tables, "Delete", "T1"));
        Assert.DoesNotContain("T1", ReadIndexedNames(tables));

        // Switching ActiveConnection invalidates cached tables & views.
        Ok(PutRef(cat, "ActiveConnection", cn2));
        Assert.Equal(["T2"], ReadIndexedNames(tables).Where(n => !n.StartsWith("MSys", StringComparison.OrdinalIgnoreCase)).ToArray());

        // External column + table added on cn2, then Tables.Refresh preserves Table object identity and populates new columns
        // sorted alphabetically by column name (BUG-HRV-165, r-q77-lab-ready-gate 5b8e327f08.a1 seq 138-156).
        DispatchObject t2Before = Item(tables, "T2");
        Ok(Method(cn2, "Execute", "ALTER TABLE T2 ADD COLUMN Extra LONG", Missing(), 129));
        Ok(Method(cn2, "Execute", "CREATE TABLE T3 (ID LONG CONSTRAINT PK_T3 PRIMARY KEY)", Missing(), 129));
        Ok(Method(tables, "Refresh"));
        Assert.Contains("T3", ReadIndexedNames(tables));
        Assert.Same(t2Before, Item(tables, "T2"));
        Assert.Equal(["Extra", "ID"], ReadIndexedNames(Recover<DispatchObject>(Ok(Get(t2Before, "Columns")))));

        // BUG-REV-080: NumericScale > Precision & DefinedSize < 0 rejected cleanly on Columns.Append/Tables.Append.
        DispatchObject badTbl = CreateAdoxTable();
        Ok(Put(badTbl, "Name", "BadNum"));
        DispatchObject badNumCols = Recover<DispatchObject>(Ok(Get(badTbl, "Columns")));
        Ok(Method(badNumCols, "Append", "N", 131)); // adNumeric
        DispatchObject badNumCol = Item(badNumCols, "N");
        Ok(Put(badNumCol, "Precision", 5));
        Ok(Put(badNumCol, "NumericScale", 6));
        Assert.NotEqual(0, Fail(Method(tables, "Append", badTbl)).Scode);

        DispatchObject badSizeTbl = CreateAdoxTable();
        Ok(Put(badSizeTbl, "Name", "BadSize"));
        DispatchObject badSizeCols = Recover<DispatchObject>(Ok(Get(badSizeTbl, "Columns")));
        Ok(Method(badSizeCols, "Append", "S", 202, -5)); // adVarWChar
        Assert.NotEqual(0, Fail(Method(tables, "Append", badSizeTbl)).Scode);
    }

    // -------------------------------------------------------------------------
    // 12. BUG-SMP-103: Command.CreateParameter with adGUID (72), Size=16, BSTR GUID string
    // -------------------------------------------------------------------------

    [Fact]
    public void BugSmp103_CommandCreateParameterGuidAcceptsBracedBstr()
    {
        AdoCommandObject cmd = CreateAdoCommand();
        DispatchObject pGuid = Recover<DispatchObject>(
            Ok(Method(cmd, "CreateParameter", "pGuid", 72, 1, 16, "{11223344-5566-7788-99AA-BBCCDDEEFF00}")));
        Assert.Equal(72, Int32Value(Ok(Get(pGuid, "Type"))));
        Assert.Equal(16, Int32Value(Ok(Get(pGuid, "Size"))));
        Assert.Equal("{11223344-5566-7788-99AA-BBCCDDEEFF00}", TextValue(Ok(Get(pGuid, "Value"))));
    }

    // -------------------------------------------------------------------------
    // 13. BUG-REV-100: Stream UTF-8 BOM position on error & line scan, Disconnected adVarBinary DefinedSize & SAFEARRAY
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev100_StreamUtf8BomPositionAndLineScan_And_DisconnectedBinaryValidation()
    {
        // (a) Stream UTF-8 invalid sequence after BOM keeps Position == 0 intact.
        AdoStreamObject st = CreateAdoStream();
        Ok(Put(st, "Type", 1)); // binary to seed BOM + invalid UTF-8 bytes
        Ok(Method(st, "Open"));
        Ok(Method(st, "Write", new byte[] { 0xEF, 0xBB, 0xBF, 0xFF, 0xFE }));
        Ok(Put(st, "Position", 0));
        Ok(Put(st, "Type", 2));
        Ok(Put(st, "Charset", "utf-8"));
        Failure badUtf8 = Fail(Method(st, "ReadText", -1));
        Assert.NotEqual(0, badUtf8.Scode);
        Assert.Equal(0, Int32Value(Ok(Get(st, "Position")))); // BOM not skipped on failed decode!
        AdoStreamObject stDest = CreateAdoStream();
        Ok(Put(stDest, "Type", 2));
        Ok(Put(stDest, "Charset", "utf-8"));
        Ok(Method(stDest, "Open"));
        Failure badCopyTo = Fail(Method(st, "CopyTo", stDest, -1));
        Assert.NotEqual(0, badCopyTo.Scode);
        Assert.Equal(0, Int32Value(Ok(Get(st, "Position")))); // CopyTo keeps BOM Position == 0 on failed UTF-8 decode
        Ok(Method(stDest, "Close"));
        Ok(Method(st, "Close"));

        // (b) Stream UTF-8 line scan stops scanning for LineSeparator at embedded NUL and tracks SkipLine / ReadText(-2) offsets.
        AdoStreamObject stLines = CreateAdoStream();
        Ok(Put(stLines, "Type", 1));
        Ok(Method(stLines, "Open"));
        Ok(Method(stLines, "Write", System.Text.Encoding.UTF8.GetBytes("ab\r\ncd\0ef\r\ngh")));
        Ok(Put(stLines, "Position", 0));
        Ok(Put(stLines, "Type", 2));
        Ok(Put(stLines, "Charset", "utf-8"));
        Ok(Put(stLines, "LineSeparator", -1)); // adCRLF
        Assert.Equal("ab", TextValue(Ok(Method(stLines, "ReadText", -2))));
        // Line 2 has embedded NUL before \r\n, so scanPrefix stops at NUL and ReadText(-2) consumes to EOS.
        Assert.Equal("cd\0ef\r\ngh", TextValue(Ok(Method(stLines, "ReadText", -2))));
        Ok(Put(stLines, "Position", 0));
        Ok(Method(stLines, "SkipLine"));
        Assert.Equal("cd\0ef\r\ngh", TextValue(Ok(Method(stLines, "ReadText", -2))));
        Ok(Method(stLines, "Close"));

        // (c) Disconnected ADTG Recordset adVarBinary (204) DefinedSize check & non-zero lower-bound SAFEARRAY
        PersistedColumn[] discCols = [new PersistedColumn("B", 204, 4, 0, 0, 0x20)];
        using var discSeedRow = new PersistedRow(
            ClientRowState.Clean,
            [OwnedVariant.TakeArray(AllocSafeArrayBytesWithLbound([1, 2], 0), VarType.UI1)],
            [OwnedVariant.TakeArray(AllocSafeArrayBytesWithLbound([1, 2], 0), VarType.UI1)],
            [false],
            0);
        using var discData = new PersistedRecordsetData(discCols, [discSeedRow], null, false);
        byte[] discAdtg = AdoAdtgCodec.Encode(discData, out Failure? discEncErr);
        Assert.Null(discEncErr);

        AdoStreamObject discStream = CreateAdoStream();
        Ok(Put(discStream, "Type", 1));
        Ok(Method(discStream, "Open"));
        Ok(Method(discStream, "Write", discAdtg));
        Ok(Put(discStream, "Position", 0));

        AdoRecordsetObject rsDisc = CreateAdoRecordset();
        Ok(Method(rsDisc, "Open", discStream));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rsDisc, "Fields")));

        Ok(Method(rsDisc, "AddNew"));
        Failure tooLong = Fail(Put(Item(flds, "B"), "Value", new byte[] { 1, 2, 3, 4, 5 }));
        Assert.Equal(unchecked((int)0x80040E21), tooLong.Scode);

        // 1D SAFEARRAY with lower bound = 1 and 3 elements [10, 20, 30]
        nint lbound1SafeArray = AllocSafeArrayBytesWithLbound([10, 20, 30], lBound: 1);
        try
        {
            MemberDecl putValue = Item(flds, "B").Declaration.Member("Value", InvokeKind.PropertyPut);
            nint cell = AllocSafeArrayVariantCell(lbound1SafeArray);
            try
            {
                Ok(Item(flds, "B").Run(putValue, [cell]));
            }
            finally
            {
                NativeMemory.Free((void*)cell);
            }
            Assert.Equal([10, 20, 30], BytesValueOf(Ok(Get(Item(flds, "B"), "Value"))));
        }
        finally
        {
            _ = SafeArrayDestroyDirect(lbound1SafeArray);
        }
        Ok(Method(rsDisc, "Close"));
        Ok(Method(discStream, "Close"));

        // (d) Reconnected client-cursor Binary column (CoerceForClientColumn) also accepts non-zero lBound SAFEARRAY cleanly.
        string binDbPath = TempPath(".accdb");
        DatabaseObject binSeed = CreateDaoDatabase(binDbPath);
        Ok(Method(binSeed, "Execute", "CREATE TABLE TB (ID LONG CONSTRAINT PK_TB PRIMARY KEY, B BINARY(4))", DbVersion120));
        Ok(Method(binSeed, "Execute", "INSERT INTO TB (ID) VALUES (1)", DbVersion120));
        Ok(Method(binSeed, "Close"));

        PersistedColumn[] recCols =
        [
            new PersistedColumn("ID", 3, 4, 10, 0, 0x10, "TB", "ID", IsKeyColumn: true),
            new PersistedColumn("B", 204, 4, 0, 0, 0x60, "TB", "B", IsKeyColumn: false),
        ];
        using var recSeedRow = new PersistedRow(
            ClientRowState.Clean,
            [OwnedVariant.FromInt32(1), OwnedVariant.Null()],
            [OwnedVariant.FromInt32(1), OwnedVariant.Null()],
            [false, false],
            0);
        using var recData = new PersistedRecordsetData(recCols, [recSeedRow], "TB", true);
        byte[] recAdtg = AdoAdtgCodec.Encode(recData, out Failure? recEncErr);
        Assert.Null(recEncErr);

        AdoStreamObject recStream = CreateAdoStream();
        Ok(Put(recStream, "Type", 1));
        Ok(Method(recStream, "Open"));
        Ok(Method(recStream, "Write", recAdtg));
        Ok(Put(recStream, "Position", 0));

        AdoConnectionObject cnBin = OpenAceConnection(binDbPath, mode: 3);
        AdoRecordsetObject rsConnBin = CreateAdoRecordset();
        Ok(Method(rsConnBin, "Open", recStream));
        Ok(PutRef(rsConnBin, "ActiveConnection", cnBin));
        Ok(Method(rsConnBin, "UpdateBatch", 3)); // binds _columnMap via TryBindToSession (_liveBinaryGuard = false)
        DispatchObject connBinFlds = Recover<DispatchObject>(Ok(Get(rsConnBin, "Fields")));
        nint connLbound1 = AllocSafeArrayBytesWithLbound([7, 8, 9, 10], lBound: 1);
        try
        {
            MemberDecl putBinVal = Item(connBinFlds, "B").Declaration.Member("Value", InvokeKind.PropertyPut);
            nint binCell = AllocSafeArrayVariantCell(connLbound1);
            try
            {
                Ok(Item(connBinFlds, "B").Run(putBinVal, [binCell]));
            }
            finally
            {
                NativeMemory.Free((void*)binCell);
            }
            Ok(Method(rsConnBin, "UpdateBatch", 3));
            Assert.Equal([7, 8, 9, 10], BytesValueOf(Ok(Get(Item(connBinFlds, "B"), "Value"))));
        }
        finally
        {
            _ = SafeArrayDestroyDirect(connLbound1);
        }
        Ok(Method(rsConnBin, "Close"));
        Ok(Method(recStream, "Close"));
    }

    private List<string> ReadIndexedNames(DispatchObject collection)
    {
        int count = Int32Value(Ok(Get(collection, "Count")));
        var names = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            names.Add(TextValue(Ok(Get(Item(collection, i), "Name"))));
        }
        return names;
    }

    private static nint AllocSafeArrayBytesWithLbound(byte[] bytes, int lBound)
    {
        nint psa = SafeArrayCreateVectorDirect((ushort)VarType.UI1, lBound, (uint)bytes.Length);
        Assert.NotEqual((nint)0, psa);
        if (bytes.Length > 0)
        {
            new ReadOnlySpan<byte>(bytes).CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, lBound), bytes.Length));
        }
        return psa;
    }

    private static nint AllocSafeArrayVariantCell(nint psa)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        cell->Vt = (ushort)(VarType.Array | VarType.UI1);
        cell->Pointer = psa;
        return (nint)cell;
    }

    [DllImport("oleaut32.dll", EntryPoint = "SafeArrayCreateVector")]
    private static extern nint SafeArrayCreateVectorDirect(ushort vt, int lLbound, uint cElements);

    [DllImport("oleaut32.dll", EntryPoint = "SafeArrayDestroy")]
    private static extern int SafeArrayDestroyDirect(nint psa);
}
