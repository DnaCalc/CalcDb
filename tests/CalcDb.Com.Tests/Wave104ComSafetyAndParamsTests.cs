using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoxCatalogObject = CalcDb.Com.Ado.AdoxCatalogObject;
using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 104 Track 2 COM/DAO/ADO parity &amp; safety tests:
/// <list type="bullet">
///   <item><c>r-sql-13b/params-positions</c> call 197: temporary <c>CreateQueryDef("", sql)</c> <c>JOIN ... ON</c> DAO <c>3296</c>.</item>
///   <item><c>BUG-CRB-019</c>: <c>IndexObject.Rebind</c> ordinal match by name, <c>ListedIndexes.Of</c> non-General fallback, and <c>TypedCall</c> null object return.</item>
///   <item><c>BUG-CRB-024</c>: <c>ComplexChildRecordsetObject</c> cursor refresh on empty/growing flat table, <c>Move</c>/<c>Invalid</c>, draft <c>Fields</c>/<c>Indexes</c> attachment retention across <c>TableDef</c> release, and <c>NewFieldObject.SetType</c> state reset.</item>
///   <item><c>BUG-CRB-013</c>: <c>AdoxTablesObject.Append</c> pre-DDL coherence and atomic <c>InProcessFileCoordinator.TryAttachSession</c> / <c>AcquireLinkedSession</c> / <c>LinkedTargetSession.Open</c> exclusive (<c>3045</c>) gating.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave104ComSafetyAndParamsTests : ComManagedTestBase
{
    private AdoxCatalogObject CreateAdoxCatalog()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        DispatchObject obj = Recover<DispatchObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
        return (AdoxCatalogObject)obj;
    }

    private nint CreateAdoxTable(string name)
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, CalcDb.Com.Ado.AdoxTableObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        DispatchObject obj = Recover<DispatchObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
        Ok(Put(obj, "Name", name));
        return ptr;
    }

    // -------------------------------------------------------------------------
    // 1. r-sql-13b/params-positions call 197 — CreateQueryDef("", sql) JOIN 3296
    // -------------------------------------------------------------------------

    [Fact]
    public void Target1_TempCreateQueryDef_JoinWithParameterInOn_Fails3296_WhileDeferredMissingTablesStillSucceed()
    {
        // evidence/r-sql-13b/params-positions (5c6047d0f4.a1 call 197):
        // db.CreateQueryDef("", "PARAMETERS p Long; SELECT x, y FROM CX INNER JOIN CY ON CX.x = p;")
        // fails DAO 3296 ("JOIN expression not supported.") from DAO.Database without IErrorInfo.
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE CX (x LONG)", 128));
        Ok(Method(db, "Execute", "CREATE TABLE CY (y LONG)", 128));

        CallResult badJoin = Method(db, "CreateQueryDef", "", "PARAMETERS p Long; SELECT x, y FROM CX INNER JOIN CY ON CX.x = p;");
        Assert.NotNull(badJoin.Failure);
        Assert.Equal(FailureKind.Dao, badJoin.Failure!.Kind);
        Assert.Equal(3296, badJoin.Failure.Scode & 0xFFFF);
        Assert.Equal("DAO.Database", badJoin.Failure.Source);
        Assert.Equal("JOIN expression not supported.", badJoin.Failure.Description);
        Assert.False(badJoin.Failure.PublishesErrorInfo);

        // Valid JOIN temporary QueryDef still succeeds.
        QueryDefObject okJoin = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT CX.x, CY.y FROM CX INNER JOIN CY ON CX.x = CY.y;")));
        Assert.NotNull(okJoin);

        // Deferred missing-table QueryDefs (with and without JOIN) remain deferred to OpenRecordset (3078), not rejected at CreateQueryDef.
        QueryDefObject missingPlain = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT * FROM MissingTable")));
        Assert.Equal(3078, Fail(Method(missingPlain, "OpenRecordset", DbOpenSnapshot)).Number);

        QueryDefObject missingJoin = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT * FROM MissingA INNER JOIN MissingB ON MissingA.x = MissingB.y")));
        Assert.Equal(3078, Fail(Method(missingJoin, "OpenRecordset", DbOpenSnapshot)).Number);
    }

    // -------------------------------------------------------------------------
    // 2. BUG-CRB-019 — IndexObject.Rebind, ListedIndexes.Of, TypedCall null return
    // -------------------------------------------------------------------------

    [Fact]
    public void Target2_BugCrb019_IndexRebind_MatchesHeldFieldsByName_And_ListedIndexesHandlesUnrecordedChars()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T (A LONG, B LONG, C LONG)", 128));
        Ok(Method(db, "Execute", "CREATE INDEX IX_AB ON T (A, B)", 128));

        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        TableDefObject td = Recover<TableDefObject>(Ok(Get(tdfs, "Item", "T")));
        DispatchObject idxs = Recover<DispatchObject>(Ok(Get(td, "Indexes")));
        DispatchObject ix = Recover<DispatchObject>(Ok(Get(idxs, "Item", "IX_AB")));
        DispatchObject ixFields = Recover<DispatchObject>(Ok(Get(ix, "Fields")));

        // Hold ONLY ordinal 1 ("B"), leaving ordinal 0 ("A") unheld before IndexObject.Rebind runs.
        DispatchObject heldB = Recover<DispatchObject>(Ok(Get(ixFields, "Item", 1)));
        Assert.Equal("B", TextValue(Ok(Get(heldB, "Name"))));

        // Rebind via TableDefs.Refresh / Indexes.Refresh after dropping and recreating IX_AB with B first, A second.
        Ok(Method(db, "Execute", "DROP INDEX IX_AB ON T", 128));
        Ok(Method(db, "Execute", "CREATE INDEX IX_AB ON T (B DESC, A ASC)", 128));
        Ok(Method(idxs, "Refresh"));

        // Held Field wrapper for "B" must still be named "B" and reflect new descending Attributes (1), not ordinal 0!
        Assert.Equal("B", TextValue(Ok(Get(heldB, "Name"))));
        Assert.Equal(1, Int32Value(Ok(Get(heldB, "Attributes"))));

        // Index.Fields(0) is now "B" (same held COM wrapper) and Index.Fields(1) is "A".
        DispatchObject rebound0 = Recover<DispatchObject>(Ok(Get(ixFields, "Item", 0)));
        DispatchObject rebound1 = Recover<DispatchObject>(Ok(Get(ixFields, "Item", 1)));
        Assert.Same(heldB, rebound0);
        Assert.Equal("A", TextValue(Ok(Get(rebound1, "Name"))));
        Assert.Equal(0, Int32Value(Ok(Get(rebound1, "Attributes"))));

        // ListedIndexes.Of with unrecorded non-ASCII character under a non-General collation returns null cleanly instead of throwing InvalidOperationException.
        IndexDescriptorRules rules = FormatDescriptor.Jet4Family.IndexDescriptor;
        DatabaseCollation german = DatabaseCollation.For(new TextSortOrder(0x0407, 0, 0))!;
        LogicalIndex[] unrecorded =
        [
            new LogicalIndex("IX_A", 0, 0, 0, 0, uint.MaxValue, 0),
            new LogicalIndex("IX_\u5000", 1, 1, 0, 0, uint.MaxValue, 0),
        ];
        Assert.Null(ListedIndexes.Of(unrecorded, rules, german));
    }

    [Fact]
    public void Target2_BugCrb019_TypedCall_NullObjectReturn_WritesZeroWithoutFault()
    {
        // Calling _DBEngine.Errors or any object-returning vtable slot through TypedCall with Results.NullObject must not AV.
        // We exercise TypedCall directly via a COM object method/get or verify StoreInterface null-pointer guard on a DispatchObject.
        InterfaceDecl decl = DaoTypes.DBEngine;
        MemberDecl errorsProp = decl.Member("Errors", InvokeKind.PropertyGet);
        DBEngineObject eng = CreateDaoEngine();
        nint engDisp = 0;
        Assert.Equal(HResults.S_OK, eng.QueryInterface(ComIids.IDispatch, &engDisp));
        nint outPtr = unchecked((nint)0x12345678L);
        int hr = TypedCall.Run(engDisp, decl, errorsProp.Slot, null, 0, (nint)(&outPtr));
        Assert.Equal(HResults.S_OK, hr);
        Assert.NotEqual(0, outPtr);
        Marshal.Release(outPtr);
        Marshal.Release(engDisp);

        // Also verify NullObject via Results.NullObject -> TypedCall.Run on a synthetic DispatchObject.
        var nullReturning = new NullObjectProbe();
        nint probeDisp = 0;
        Assert.Equal(HResults.S_OK, nullReturning.QueryInterface(ComIids.IDispatch, &probeDisp));
        nullReturning.Release();
        nint nullOut = unchecked((nint)0x12345678L);
        int nullHr = TypedCall.Run(probeDisp, decl, errorsProp.Slot, null, 0, (nint)(&nullOut));
        Assert.Equal(HResults.S_OK, nullHr);
        Assert.Equal(0, nullOut);
        Marshal.Release(probeDisp);
    }

    private sealed class NullObjectProbe : DispatchObject
    {
        private static readonly nint Vtable = DualEntries.Build(DaoTypes.DBEngine);
        private static readonly OperationTable Ops = new OperationTable(DaoTypes.DBEngine)
            .Get("Errors", static (_, _) => Results.NullObject);

        public NullObjectProbe() : base(DaoTypes.DBEngine, Vtable) { }

        protected override Operation? Find(MemberDecl member) => Ops.Find(member);
    }

    // -------------------------------------------------------------------------
    // 3. BUG-CRB-024 — ComplexChildRecordset cursor refresh, Move/Invalid, NewTableDef attachment retention & SetType
    // -------------------------------------------------------------------------

    [Fact]
    public void Target3_BugCrb024_ComplexChild_SequentialAddUpdateEditDelete_And_MoveInvalid()
    {
        string path = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE Items (ID COUNTER CONSTRAINT PK_Items PRIMARY KEY, Label TEXT(20))", 128));
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject td = Recover<DispatchObject>(Ok(Get(tdfs, "Item", "Items")));
        Ok(Method(Recover<DispatchObject>(Ok(Get(td, "Fields"))), "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "Tags", 109)))));
        Ok(Method(db, "Execute", "INSERT INTO Items (Label) VALUES ('row1')", 128));

        // 1) Initially empty complex child: sequential AddNew -> Update -> Edit -> Update -> Delete (outside txn)
        // must refresh the cached empty cursor rather than failing InvalidBookmark.
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM Items", DbOpenDynaset)));
        Ok(Method(rs, "Edit"));
        ComplexChildRecordsetObject child = Recover<ComplexChildRecordsetObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "Item", "Tags"))), "Value")));
        ComplexChildFieldsObject childFields = Recover<ComplexChildFieldsObject>(Ok(Get(child, "Fields")));
        ComplexChildFieldObject childVal = Recover<ComplexChildFieldObject>(Ok(Get(childFields, "Item", "Value")));

        Assert.False(child.Invalid);
        Assert.False(childFields.Invalid);
        Assert.False(childVal.Invalid);

        // Move(0) and Move(1) on empty child must fail 3021 ("No current record.").
        Assert.Equal(3021, Fail(Method(child, "Move", 0)).Number);
        Assert.Equal(3021, Fail(Method(child, "Move", 1)).Number);

        // Sequential AddNew -> Update #1 (was empty, now has 1 row at EOF).
        Ok(Method(child, "AddNew"));
        Ok(Put(childVal, "Value", "alpha"));
        Ok(Method(child, "Update"));

        // AddNew -> Update #2 (now 2 rows).
        Ok(Method(child, "AddNew"));
        Ok(Put(childVal, "Value", "beta"));
        Ok(Method(child, "Update"));

        // MoveFirst, then Move(1) to "beta".
        Ok(Method(child, "MoveFirst"));
        Assert.Equal("alpha", TextValue(Ok(Get(childVal, "Value"))));
        Ok(Method(child, "Move", 1));
        Assert.Equal("beta", TextValue(Ok(Get(childVal, "Value"))));

        // Edit -> Update on newly inserted row (previously threw InvalidBookmark because _cursor stayed PositionTag.Empty!).
        Ok(Method(child, "Edit"));
        Ok(Put(childVal, "Value", "beta-edited"));
        Ok(Method(child, "Update"));
        Assert.Equal("beta-edited", TextValue(Ok(Get(childVal, "Value"))));

        // Delete on newly inserted row.
        Ok(Method(child, "Delete"));
        Assert.Equal(3021, Fail(Method(child, "Move", 0)).Number);
        Ok(Method(child, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(child, "EOF"))));
        Assert.Equal(3021, Fail(Method(child, "Move", 0)).Number);

        // Bad Rows argument fails coercion cleanly (DISP_E_TYPEMISMATCH on direct Run; 3421 via IDispatch).
        Assert.Equal(HResults.DISP_E_TYPEMISMATCH, Fail(Method(child, "Move", "not-a-number")).Scode);

        Ok(Method(rs, "Update"));

        // After parent Update(), child/fields/field Invalid flips true and calls fail 3420.
        Assert.True(child.Invalid);
        Assert.True(childFields.Invalid);
        Assert.True(childVal.Invalid);
        Assert.Equal(3420, Fail(Get(child, "Name")).Number);
        Assert.Equal(3420, Fail(Get(childFields, "Count")).Number);
        Assert.Equal(3420, Fail(Get(childVal, "Name")).Number);

        Ok(Method(rs, "Close"));

        // 2) Inside an explicit transaction, LiveSource() dynamically tracks TransactionCoordinator overlay for child reads & writes.
        Ok(Method(eng, "BeginTrans"));
        DispatchObject rsTxn = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM Items", DbOpenDynaset)));
        Ok(Method(rsTxn, "Edit"));
        ComplexChildRecordsetObject childTxn = Recover<ComplexChildRecordsetObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(rsTxn, "Fields"))), "Item", "Tags"))), "Value")));
        ComplexChildFieldObject childTxnVal = Recover<ComplexChildFieldObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(childTxn, "Fields"))), "Item", "Value")));
        Ok(Method(childTxn, "AddNew"));
        Ok(Put(childTxnVal, "Value", "gamma-txn"));
        Ok(Method(childTxn, "Update"));
        Ok(Method(childTxn, "MoveFirst"));
        Assert.Equal("alpha", TextValue(Ok(Get(childTxnVal, "Value"))));
        Ok(Method(childTxn, "Move", 1));
        Assert.Equal("gamma-txn", TextValue(Ok(Get(childTxnVal, "Value"))));
        Ok(Method(rsTxn, "Update"));
        Ok(Method(eng, "CommitTrans"));
        Ok(Method(rsTxn, "Close"));

        // Reopen and verify "alpha" and "gamma-txn" persisted cleanly.
        DispatchObject rs2 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM Items", DbOpenSnapshot)));
        ComplexChildRecordsetObject child2 = Recover<ComplexChildRecordsetObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(rs2, "Fields"))), "Item", "Tags"))), "Value")));
        ComplexChildFieldObject child2Val = Recover<ComplexChildFieldObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(child2, "Fields"))), "Item", "Value")));
        Assert.Equal("alpha", TextValue(Ok(Get(child2Val, "Value"))));
        Ok(Method(child2, "MoveNext"));
        Assert.Equal("gamma-txn", TextValue(Ok(Get(child2Val, "Value"))));
        Ok(Method(child2, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(child2, "EOF"))));
        Ok(Method(child2, "Close"));
        Assert.True(child2.Invalid);
        Ok(Method(rs2, "Close"));
    }

    [Fact]
    public void Target3_BugCrb024_DraftFieldsAndIndexes_StayAttachedAfterTableDefRelease_And_SetTypeResetsExtendedState()
    {
        string path = TempPath(".accdb");
        DatabaseObject seedDb = CreateDaoDatabase(path);
        Ok(Method(seedDb, "Close"));
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false);
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));

        // Create a draft TableDef, hold td.Fields & td.Indexes, append td, then release td immediately!
        CallResult tdRes = Method(db, "CreateTableDef", "DraftHeld");
        Assert.Null(tdRes.Failure);
        nint tdPtr = tdRes.HasScalar ? tdRes.Scalar.Pointer : tdRes.Value!.Pointer->Pointer;
        NewTableDefObject td = ComObject.Recover<NewTableDefObject>(tdPtr);

        NewFieldsObject heldFields = Recover<NewFieldsObject>(Ok(Get(td, "Fields")));
        NewIndexesObject heldIndexes = Recover<NewIndexesObject>(Ok(Get(td, "Indexes")));

        // Test NewFieldObject.SetType clearing stale IsAttachedDecimal and ExtendedKind.
        NewFieldObject fDecToLong = Recover<NewFieldObject>(Ok(Method(td, "CreateField", "FDecToLong", 20)));
        Assert.True(fDecToLong.IsAttachedDecimal);
        Ok(Put(fDecToLong, "Type", 4));
        Assert.False(fDecToLong.IsAttachedDecimal);
        Ok(Method(heldFields, "Append", fDecToLong));

        NewFieldObject fBigToText = Recover<NewFieldObject>(Ok(Method(td, "CreateField", "FBigToText", 16)));
        Ok(Put(fBigToText, "Type", 10));
        Ok(Put(fBigToText, "AllowZeroLength", true));
        Ok(Method(heldFields, "Append", fBigToText));

        NewFieldObject fDt2ToLong = Recover<NewFieldObject>(Ok(Method(td, "CreateField", "FDt2ToLong", 26)));
        Ok(Put(fDt2ToLong, "Type", 4));
        Ok(Method(heldFields, "Append", fDt2ToLong));

        Ok(Method(tdfs, "Append", td));

        // Release the draft NewTableDefObject while keeping heldFields and heldIndexes alive!
        Marshal.Release(tdPtr);

        // heldFields and heldIndexes must STILL forward to the attached TableDef (never revert to draft!).
        Assert.Equal((short)3, Int16Value(Ok(Get(heldFields, "Count"))));
        DispatchObject f0 = Recover<DispatchObject>(Ok(Get(heldFields, "Item", "FDecToLong")));
        DispatchObject f1 = Recover<DispatchObject>(Ok(Get(heldFields, "Item", "FBigToText")));
        DispatchObject f2 = Recover<DispatchObject>(Ok(Get(heldFields, "Item", "FDt2ToLong")));
        Assert.Equal((short)4, Int16Value(Ok(Get(f0, "Type"))));
        Assert.Equal((short)10, Int16Value(Ok(Get(f1, "Type"))));
        Assert.Equal((short)4, Int16Value(Ok(Get(f2, "Type"))));

        // Appending a new index via heldIndexes after td release must persist to the attached TableDef!
        NewIndexObject ix = Recover<NewIndexObject>(Ok(Method(Recover<DispatchObject>(Ok(Get(tdfs, "Item", "DraftHeld"))), "CreateIndex", "IX_F0")));
        DispatchObject ixField = Recover<DispatchObject>(Ok(Method(ix, "CreateField", "FDecToLong")));
        Ok(Method(Recover<DispatchObject>(Ok(Get(ix, "Fields"))), "Append", ixField));
        Ok(Method(heldIndexes, "Append", ix));
        Assert.Equal((short)1, Int16Value(Ok(Get(heldIndexes, "Count"))));

        // Dropping the table invalidates heldFields & heldIndexes (Invalid == true -> 3420).
        Ok(Method(tdfs, "Delete", "DraftHeld"));
        Assert.True(heldFields.Invalid);
        Assert.True(heldIndexes.Invalid);
        Assert.Equal(3420, Fail(Get(heldFields, "Count")).Number);
        Assert.Equal(3420, Fail(Get(heldIndexes, "Count")).Number);
    }

    // -------------------------------------------------------------------------
    // 4. BUG-CRB-013 — AdoxTablesObject.Append coherence & atomic HasExclusiveConflict
    // -------------------------------------------------------------------------

    [Fact]
    public void Target4_BugCrb013_AdoxTablesAppend_DetectsExternalCatalogWrite_And_ExclusiveConflictsOnLinks()
    {
        string targetPath = TempPath(".accdb");
        string hostPath = TempPath(".accdb");

        DatabaseObject targetDb = CreateDaoDatabase(targetPath);
        Ok(Method(targetDb, "Execute", "CREATE TABLE Src (ID LONG CONSTRAINT PK_Src PRIMARY KEY, V TEXT(20))", 128));
        Ok(Method(targetDb, "Execute", "INSERT INTO Src (ID, V) VALUES (1, 'hello')", 128));
        Ok(Method(targetDb, "Close"));

        DatabaseObject hostDb = CreateDaoDatabase(hostPath);
        Ok(Method(hostDb, "Execute", "CREATE TABLE LocalT (ID LONG CONSTRAINT PK_LocalT PRIMARY KEY)", 128));
        NewTableDefObject linkDraft = Recover<NewTableDefObject>(Ok(Method(hostDb, "CreateTableDef", "LK")));
        Ok(Put(linkDraft, "Connect", $";DATABASE={targetPath}"));
        Ok(Put(linkDraft, "SourceTableName", "Src"));
        Ok(Method(Recover<DispatchObject>(Ok(Get(hostDb, "TableDefs"))), "Append", linkDraft));
        Ok(Method(hostDb, "Close"));

        // 4a. ADOX.Tables.Append detects external DAO catalog writes (NotModelled.CrossSessionDdlStaleCatalog) and refreshes cleanly otherwise.
        AdoConnectionObject cn = OpenAceConnection(hostPath, mode: 3);
        AdoxCatalogObject cat = CreateAdoxCatalog();
        Ok(PutRef(cat, "ActiveConnection", cn));
        DispatchObject adoxTables = Recover<DispatchObject>(Ok(Get(cat, "Tables")));

        DatabaseObject daoPeer = OpenDaoPath(hostPath);
        Ok(Method(daoPeer, "Execute", "CREATE TABLE DaoPeerT (ID LONG)", 128));
        Ok(Method(daoPeer, "Close"));

        nint staleTblPtr = CreateAdoxTable("AdoxStaleT");
        DispatchObject staleTbl = ComObject.Recover<DispatchObject>(staleTblPtr);
        Ok(Method(Recover<DispatchObject>(Ok(Get(staleTbl, "Columns"))), "Append", "ID", 3));
        Failure staleFail = Fail(Method(adoxTables, "Append", staleTbl));
        Assert.Equal(FailureKind.NotModelled, staleFail.Kind);
        Assert.StartsWith("NotModelled.CrossSessionDdlStaleCatalog:", staleFail.Description, StringComparison.Ordinal);

        // Fresh ADO connection without stale external catalog writes succeeds with ADOX.Tables.Append.
        Ok(Method(cn, "Close"));
        AdoConnectionObject cnFresh = OpenAceConnection(hostPath, mode: 3);
        AdoxCatalogObject catFresh = CreateAdoxCatalog();
        Ok(PutRef(catFresh, "ActiveConnection", cnFresh));
        DispatchObject freshTables = Recover<DispatchObject>(Ok(Get(catFresh, "Tables")));
        nint okTblPtr = CreateAdoxTable("AdoxNewT");
        DispatchObject okTbl = ComObject.Recover<DispatchObject>(okTblPtr);
        Ok(Method(Recover<DispatchObject>(Ok(Get(okTbl, "Columns"))), "Append", "ID", 3));
        Ok(Method(freshTables, "Append", okTbl));
        Ok(Method(cnFresh, "Close"));

        // 4b. When target.accdb is held exclusively by ADO Mode=12, unrecorded DAO/ADO linked-target FileInUse routes refuse cleanly with NotModelled.LinkedTargetExclusiveConflict.
        AdoConnectionObject exclTargetCn = OpenAceConnection(targetPath, mode: 12);
        DBEngineObject engHost = CreateDaoEngine(fresh: true);
        DatabaseObject hostOpen = OpenDaoPath(hostPath, exclusive: false, readOnly: false, engine: engHost);

        Failure sqlConflict = Fail(Method(hostOpen, "OpenRecordset", "SELECT ID, V FROM LK", DbOpenSnapshot));
        Assert.Equal(FailureKind.NotModelled, sqlConflict.Kind);
        Assert.StartsWith("NotModelled.LinkedTargetExclusiveConflict:", sqlConflict.Description, StringComparison.Ordinal);

        Failure linkedRsConflict = Fail(Method(hostOpen, "OpenRecordset", "LK", DbOpenSnapshot));
        Assert.Equal(FailureKind.NotModelled, linkedRsConflict.Kind);
        Assert.StartsWith("NotModelled.LinkedTargetExclusiveConflict:", linkedRsConflict.Description, StringComparison.Ordinal);

        // TableDefs.Append and TableDef.RefreshLink against an ADO Mode=12 exclusive target also refuse NotModelled.LinkedTargetExclusiveConflict.
        DispatchObject hostTdfs = Recover<DispatchObject>(Ok(Get(hostOpen, "TableDefs")));
        NewTableDefObject blockedAppend = Recover<NewTableDefObject>(Ok(Method(hostOpen, "CreateTableDef", "LK_Blocked")));
        Ok(Put(blockedAppend, "Connect", $";DATABASE={targetPath}"));
        Ok(Put(blockedAppend, "SourceTableName", "Src"));
        Failure appendConflict = Fail(Method(hostTdfs, "Append", blockedAppend));
        Assert.Equal(FailureKind.NotModelled, appendConflict.Kind);
        Assert.StartsWith("NotModelled.LinkedTargetExclusiveConflict:", appendConflict.Description, StringComparison.Ordinal);

        DispatchObject lkTd = Recover<DispatchObject>(Ok(Get(hostTdfs, "Item", "LK")));
        Failure refreshConflict = Fail(Method(lkTd, "RefreshLink"));
        Assert.Equal(FailureKind.NotModelled, refreshConflict.Kind);
        Assert.StartsWith("NotModelled.LinkedTargetExclusiveConflict:", refreshConflict.Description, StringComparison.Ordinal);

        // ADO SQL (Recordset.Open & Connection.Execute) over a linked table whose target is exclusively held also refuses NotModelled.LinkedTargetExclusiveConflict instead of 3078.
        AdoConnectionObject adoHost = OpenAceConnection(hostPath, mode: 3);
        CalcDb.Com.Ado.RecordsetObject adoRs = CreateAdoRecordset();
        Failure adoSelectConflict = Fail(Method(adoRs, "Open", "SELECT ID, V FROM LK", adoHost, 0, 1, 1));
        Assert.Equal(FailureKind.NotModelled, adoSelectConflict.Kind);
        Assert.StartsWith("NotModelled.LinkedTargetExclusiveConflict:", adoSelectConflict.Description, StringComparison.Ordinal);

        Failure adoExecConflict = Fail(Method(adoHost, "Execute", "SELECT ID, V FROM LK"));
        Assert.Equal(FailureKind.NotModelled, adoExecConflict.Kind);
        Assert.StartsWith("NotModelled.LinkedTargetExclusiveConflict:", adoExecConflict.Description, StringComparison.Ordinal);

        // LinkedTargetSession.Open also refuses with LinkedTargetError.FileInUse while ADO Mode=12 holds target.accdb!
        LinkedTargetSession? directTarget = LinkedTargetSession.Open(targetPath, out LinkedTargetError targetErr, out _);
        Assert.Null(directTarget);
        Assert.Equal(LinkedTargetError.FileInUse, targetErr);

        Ok(Method(exclTargetCn, "Close"));

        // Once exclusive holder closes, LinkedTargetSession.Open, DAO, and ADO linked reads succeed (transient FileInUse was not cached).
        using (LinkedTargetSession? directOk = LinkedTargetSession.Open(targetPath, out LinkedTargetError okErr, out _))
        {
            Assert.NotNull(directOk);
            Assert.Equal(LinkedTargetError.None, okErr);
        }

        CalcDb.Com.Ado.RecordsetObject adoRsAfter = CreateAdoRecordset();
        Ok(Method(adoRsAfter, "Open", "SELECT ID, V FROM LK", adoHost, 0, 1, 1));
        Assert.Equal("hello", TextValue(Ok(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(adoRsAfter, "Fields"))), "Item", "V"))), "Value"))));
        Ok(Method(adoRsAfter, "Close"));
        Ok(Method(adoHost, "Close"));

        // When target.accdb is held exclusively by a DIFFERENT DBEngine binding, hostOpen refuses NotModelled.LinkedTargetExclusiveConflict too!
        DBEngineObject engTarget = CreateDaoEngine(fresh: true);
        DatabaseObject targetExclDao = OpenDaoPath(targetPath, exclusive: true, readOnly: false, engine: engTarget);
        Failure crossEngineConflict = Fail(Method(hostOpen, "OpenRecordset", "SELECT ID, V FROM LK", DbOpenSnapshot));
        Assert.Equal(FailureKind.NotModelled, crossEngineConflict.Kind);
        Assert.StartsWith("NotModelled.LinkedTargetExclusiveConflict:", crossEngineConflict.Description, StringComparison.Ordinal);
        Ok(Method(targetExclDao, "Close"));

        // When target.accdb is held exclusively by the SAME DBEngine binding, TableDefs.Append, RefreshLink, and linked reads all succeed!
        DatabaseObject targetSameEngExcl = OpenDaoPath(targetPath, exclusive: true, readOnly: false, engine: engHost);
        NewTableDefObject sameEngLink = Recover<NewTableDefObject>(Ok(Method(hostOpen, "CreateTableDef", "LK_SameEng")));
        Ok(Put(sameEngLink, "Connect", $";DATABASE={targetPath}"));
        Ok(Put(sameEngLink, "SourceTableName", "Src"));
        Ok(Method(hostTdfs, "Append", sameEngLink));
        Ok(Method(lkTd, "RefreshLink"));

        DispatchObject rsLinkedOk = Recover<DispatchObject>(Ok(Method(hostOpen, "OpenRecordset", "SELECT ID, V FROM LK", DbOpenSnapshot)));
        Assert.Equal("hello", TextValue(Ok(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(rsLinkedOk, "Fields"))), "Item", "V"))), "Value"))));
        Ok(Method(rsLinkedOk, "Close"));
        Ok(Method(targetSameEngExcl, "Close"));

        // Self-linked TableDefs.Append + RefreshLink + DAO/ADO SELECT under an exclusive open also succeed!
        DatabaseObject selfExcl = OpenDaoPath(targetPath, exclusive: true, readOnly: false, engine: engHost);
        DispatchObject selfTdfs = Recover<DispatchObject>(Ok(Get(selfExcl, "TableDefs")));
        NewTableDefObject selfLink = Recover<NewTableDefObject>(Ok(Method(selfExcl, "CreateTableDef", "LK_Self")));
        Ok(Put(selfLink, "Connect", $";DATABASE={targetPath}"));
        Ok(Put(selfLink, "SourceTableName", "Src"));
        Ok(Method(selfTdfs, "Append", selfLink));
        DispatchObject selfLinkTd = Recover<DispatchObject>(Ok(Get(selfTdfs, "Item", "LK_Self")));
        Ok(Method(selfLinkTd, "RefreshLink"));
        DispatchObject selfLinkRs = Recover<DispatchObject>(Ok(Method(selfExcl, "OpenRecordset", "SELECT ID, V FROM LK_Self", DbOpenSnapshot)));
        Assert.Equal("hello", TextValue(Ok(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(selfLinkRs, "Fields"))), "Item", "V"))), "Value"))));
        Ok(Method(selfLinkRs, "Close"));
        Ok(Method(selfExcl, "Close"));
        Ok(Method(hostOpen, "Close"));

        // ADO self-linked query (hostPath == linkedEntry.Database) resolves via host session without LinkedTargetSession.Open!
        AdoConnectionObject adoSelf = OpenAceConnection(targetPath, mode: 12);
        CalcDb.Com.Ado.RecordsetObject adoSelfRs = CreateAdoRecordset();
        Ok(Method(adoSelfRs, "Open", "SELECT ID, V FROM LK_Self", adoSelf, 0, 1, 1));
        Assert.Equal("hello", TextValue(Ok(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(adoSelfRs, "Fields"))), "Item", "V"))), "Value"))));
        Ok(Method(adoSelfRs, "Close"));
        Ok(Method(adoSelf, "Close"));
    }

    [Fact]
    public void Target4_BugCrb013_InProcessFileCoordinator_TryAttachSession_IsAtomicUnderGate()
    {
        string path = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(path);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG)", 128));
        Ok(Method(seed, "Close"));

        InProcessFileCoordinator coord = FileSessionPool.GetOrCreateCoordinator(path);
        try
        {
            static ComDatabaseSession OpenRawSession(string p, bool exclusive, bool readOnly)
            {
                SessionFile file = SessionFile.OpenReader(p, out _)!;
                byte[] header = new byte[4096];
                Assert.Equal(TransferStatus.Complete, file.ReadAt(0, header).Status);
                Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(header, out FileProfile? profile));
                FormatDescriptor fmt = profile!.Descriptor;
                Assert.True(DatabaseProtection.TryAuthenticate(header, null, out _, out IFormatPageCipher cipher, out _, fmt));
                ulong pages = file.GetExtent() / (ulong)fmt.PageSize;
                PageCache cache = file.CreateCache(fmt.PageSize, 16, null, cipher, out var enc);
                CatalogSnapshot catalog = CatalogBootstrap.Open(cache, fmt, pages, out _, readProperties: true)!;
                return new ComDatabaseSession(file, null, cache, profile, DatabaseHeader.Decode(header, fmt), pages, catalog, readOnly, "Test", exclusive: exclusive, encryptedFile: enc);
            }

            ComDatabaseSession sExcl = OpenRawSession(path, exclusive: true, readOnly: false);
            ComDatabaseSession sShared = OpenRawSession(path, exclusive: false, readOnly: false);
            try
            {
                Assert.True(sExcl.TryAttachFileCoordinator(coord, EngineKind.Ado, out _, out _, out _, out _));
                Assert.False(sShared.TryAttachFileCoordinator(coord, EngineKind.Dao, out EngineKind holderKind, out bool holderExcl, out bool holderRo, out _));
                Assert.Equal(EngineKind.Ado, holderKind);
                Assert.True(holderExcl);
                Assert.False(holderRo);
            }
            finally
            {
                sExcl.DisposeAll();
                sShared.DisposeAll();
            }
        }
        finally
        {
            FileSessionPool.ReleaseCoordinatorIfEmpty(coord);
        }
    }
}
