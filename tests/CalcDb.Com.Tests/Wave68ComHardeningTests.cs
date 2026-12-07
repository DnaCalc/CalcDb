using System.Runtime.InteropServices;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;
using CalcDb.Values;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 68 managed COM hardening and <c>r-q75-lab-ready-gate</c> COM parity tests
/// (Part A: <c>BUG-REV-053/055/056/058/059/061/064/066/067/069</c>, <c>BUG-CRB-098/099</c>;
/// Part B: <c>BUG-SMP-034/052/073/076/079</c>).
/// </summary>
public sealed unsafe class Wave68ComHardeningTests : ComManagedTestBase
{
    private nint AllocUnmanaged(int bytes)
    {
        nint ptr = (nint)NativeMemory.AllocZeroed((nuint)bytes);
        _unmanagedAllocs.Add(ptr);
        return ptr;
    }

    private readonly List<nint> _unmanagedAllocs = [];
    private readonly List<DatabaseObject> _openedDatabases = [];

    public override void Dispose()
    {
        foreach (DatabaseObject db in _openedDatabases)
        {
            if (!db.Closed)
            {
                _ = Method(db, "Close");
            }
        }
        _openedDatabases.Clear();
        foreach (nint ptr in _unmanagedAllocs)
        {
            NativeMemory.Free((void*)ptr);
        }
        _unmanagedAllocs.Clear();
        base.Dispose();
    }

    private nint MakeByRefArg(VarType elementVt, Action<nint> writeTarget)
    {
        nint targetPtr = AllocUnmanaged(24);
        writeTarget(targetPtr);
        NativeVariant cell = default;
        cell.Vt = (ushort)(VarType.ByRef | elementVt);
        cell.Pointer = targetPtr;
        return AllocVariant(cell);
    }

    private nint AllocVariant(NativeVariant cell)
    {
        nint mem = AllocUnmanaged(sizeof(NativeVariant));
        *(NativeVariant*)mem = cell;
        return mem;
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
        byte[] bytes = shape[0].Count == 0
            ? []
            : new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, shape[0].Lower), shape[0].Count).ToArray();
        result.ReleaseUntaken();
        return bytes;
    }

    // -------------------------------------------------------------------------
    // BUG-REV-056 & BUG-REV-058: ClearOverlaySchemaCache Use-After-Free
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev056_Ado_ClearOverlaySchemaCache_retires_semantics_while_recordset_is_open()
    {
        string path = TempPath(".accdb");
        DatabaseObject setup = CreateDaoDatabase(path);
        Ok(Method(setup, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        Ok(Method(cn, "BeginTrans"));
        Ok(Method(cn, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG NOT NULL)"));
        Ok(Method(cn, "Execute", "INSERT INTO T VALUES (1, 10)"));

        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", 2));
        Ok(Method(rs, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 1, 3, 1));
        Assert.Equal(10, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "V"), "Value"))));

        // CommitTrans clears _overlayEditContexts; T's MutationSemantics must remain alive for rs.AddNew/Update.
        Ok(Method(cn, "CommitTrans"));

        Ok(Method(rs, "AddNew"));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Ok(Put(Item(flds, "ID"), "Value", 2));
        // Must enforce NOT NULL compiled during BeginTrans without ObjectDisposedException
        Failure missingRequired = Fail(Method(rs, "Update"));
        Assert.NotEqual(HResults.S_OK, missingRequired.Scode);
        Ok(Put(Item(flds, "V"), "Value", 20));
        Ok(Method(rs, "Update"));

        Ok(Method(rs, "Requery"));
        List<Dictionary<string, object?>> rows = ReadAdoRows(rs);
        Assert.Equal(2, rows.Count);
        Assert.Equal(20, rows[1]["V"]);

        Ok(Method(rs, "Close"));
        Ok(Method(cn, "Close"));
    }

    [Fact]
    public void BugRev058_Dao_ClearOverlaySchemaCache_retires_semantics_while_recordset_is_open()
    {
        string path = TempPath(".accdb");
        DatabaseObject setup = CreateDaoDatabase(path);
        Ok(Method(setup, "Close"));

        DBEngineObject eng = CreateDaoEngine();
        WorkspaceObject ws = (WorkspaceObject)Item(Recover<DispatchObject>(Ok(Get(eng, "Workspaces"))), 0);
        DatabaseObject db = OpenDaoPath(path, readOnly: false, engine: eng);

        Ok(Method(ws, "BeginTrans"));
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG NOT NULL)", 128));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 10)", 128));

        RecordsetObject rs = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "T", DbOpenDynaset)));
        Ok(Method(ws, "CommitTrans"));

        Ok(Method(rs, "AddNew"));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Ok(Put(Item(flds, "ID"), "Value", 2));
        AssertDaoError(Method(rs, "Update"), 3314);
        Ok(Put(Item(flds, "V"), "Value", 20));
        Ok(Method(rs, "Update"));
        Ok(Method(rs, "MoveLast"));
        Assert.Equal(20, Int32Value(Ok(Get(Item(flds, "V"), "Value"))));

        Ok(Method(rs, "Close"));
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // BUG-REV-059: Non-General Database NameOrderComparer must refuse NotModelled.SortOrder
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev059_Dao_non_general_collation_with_underscore_never_throws_Defect()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120, ";LANGID=0x0407;CP=1252;COUNTRY=0");
        Ok(Method(db, "Execute", "CREATE TABLE Table_1 (ID LONG CONSTRAINT PK_1 PRIMARY KEY)", 128));
        Ok(Method(db, "Execute", "CREATE TABLE Table_2 (ID LONG CONSTRAINT PK_2 PRIMARY KEY)", 128));
        _ = Ok(Method(db, "CreateQueryDef", "Q_1", "SELECT ID FROM Table_1"));
        _ = Ok(Method(db, "CreateQueryDef", "Q_2", "SELECT ID FROM Table_2"));
        Ok(Method(db, "Close"));

        DatabaseObject reopened = OpenDaoPath(path, readOnly: false);
        CallResult tdfRes = Get(reopened, "TableDefs");
        if (tdfRes.Failure is { } tdfFail)
        {
            Assert.Equal(FailureKind.NotModelled, tdfFail.Kind);
            Assert.StartsWith("NotModelled.SortOrder", tdfFail.Description, StringComparison.Ordinal);
        }
        else
        {
            List<string> tables = EnumerateNames(Recover<DispatchObject>(tdfRes));
            Assert.Contains("Table_1", tables);
            Assert.Contains("Table_2", tables);
        }

        CallResult qdfRes = Get(reopened, "QueryDefs");
        if (qdfRes.Failure is { } qdfFail)
        {
            Assert.Equal(FailureKind.NotModelled, qdfFail.Kind);
            Assert.StartsWith("NotModelled.SortOrder", qdfFail.Description, StringComparison.Ordinal);
        }
        else
        {
            List<string> queries = EnumerateNames(Recover<DispatchObject>(qdfRes));
            Assert.Contains("Q_1", queries);
            Assert.Contains("Q_2", queries);
        }

        Ok(Method(reopened, "Close"));
    }

    // -------------------------------------------------------------------------
    // BUG-REV-055 & BUG-REV-053: ByRefValues.Dereference & TypedCall vtable returns
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev055_ByRefValues_Dereference_handles_SafeArray_Decimal_I8_primitives_and_two_hop_variant()
    {
        byte[] rawBytes = [1, 2, 3, 4];
        nint psa = SafeArrays.Create(VarType.UI1, (0, rawBytes.Length));
        rawBytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, 0), rawBytes.Length));
        using (OwnedVariant.TakeArray(psa, VarType.UI1))
        {
            nint arrRef = MakeByRefArg(VarType.Array | VarType.UI1, p => *(nint*)p = psa);
            NativeVariant arrVal = ByRefValues.Dereference((NativeVariant*)arrRef);
            Assert.Equal((ushort)(VarType.Array | VarType.UI1), arrVal.Vt);
            Assert.Equal(psa, arrVal.Pointer);
        }

        NativeVariant decCell = OwnedVariant.DecimalCell(new DecimalValue(2, true, 0, 12345));
        nint decRaw = AllocUnmanaged(16);
        Buffer.MemoryCopy(&decCell, (void*)decRaw, 16, 16);
        nint decRef = AllocVariant(new NativeVariant { Vt = (ushort)(VarType.ByRef | VarType.Decimal), Pointer = decRaw });
        NativeVariant decVal = ByRefValues.Dereference((NativeVariant*)decRef);
        Assert.Equal((ushort)VarType.Decimal, decVal.Vt);
        Assert.Equal(new DecimalValue(2, true, 0, 12345), OwnedVariant.ReadDecimal(decVal));

        nint i8Ref = MakeByRefArg(VarType.I8, p => *(long*)p = 9_000_000_000_123L);
        NativeVariant i8Val = ByRefValues.Dereference((NativeVariant*)i8Ref);
        Assert.Equal((ushort)VarType.I8, i8Val.Vt);
        Assert.Equal(9_000_000_000_123L, i8Val.Int64);

        nint i1Ref = MakeByRefArg(VarType.I1, p => *(sbyte*)p = -42);
        NativeVariant i1Val = ByRefValues.Dereference((NativeVariant*)i1Ref);
        Assert.Equal((ushort)VarType.I1, i1Val.Vt);
        Assert.Equal(-42L, i1Val.Int64);

        nint ui2Ref = MakeByRefArg(VarType.UI2, p => *(ushort*)p = 60000);
        NativeVariant ui2Val = ByRefValues.Dereference((NativeVariant*)ui2Ref);
        Assert.Equal((ushort)VarType.UI2, ui2Val.Vt);
        Assert.Equal(60000L, ui2Val.Int64);

        nint ui4Ref = MakeByRefArg(VarType.UI4, p => *(uint*)p = 3_000_000_000U);
        NativeVariant ui4Val = ByRefValues.Dereference((NativeVariant*)ui4Ref);
        Assert.Equal((ushort)VarType.UI4, ui4Val.Vt);
        Assert.Equal(3_000_000_000L, ui4Val.Int64);

        nint varRef = MakeByRefArg(VarType.Variant, outerPtr =>
        {
            *(NativeVariant*)outerPtr = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 777 };
        });
        NativeVariant derefVar = ByRefValues.Dereference((NativeVariant*)varRef);
        Assert.Equal((ushort)VarType.I4, derefVar.Vt);
        Assert.Equal(777L, derefVar.Int64);

        // One-level rule: nested ByRef (VT_BYREF|VT_VARIANT -> VT_BYREF|VT_I4) stops at the inner ByRef tag.
        nint innerTarget = AllocUnmanaged(sizeof(long));
        *(long*)innerTarget = 888;
        nint nestedRef = MakeByRefArg(VarType.Variant, outerPtr =>
        {
            *(NativeVariant*)outerPtr = new NativeVariant { Vt = (ushort)(VarType.ByRef | VarType.I4), Pointer = innerTarget };
        });
        NativeVariant nestedVal = ByRefValues.Dereference((NativeVariant*)nestedRef);
        Assert.Equal((ushort)(VarType.ByRef | VarType.I4), nestedVal.Vt);
    }

    [Fact]
    public void BugRev053_TypedCall_supports_VT_UNKNOWN_NewEnum_and_VT_DATE_DateCreated()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T1 (ID LONG)", 128));
        DispatchObject tableDefs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        nint tdfDispatch = 0;
        Assert.Equal(HResults.S_OK, tableDefs.QueryInterface(ComIids.IDispatch, &tdfDispatch));
        try
        {
            MemberDecl newEnumMember = tableDefs.Declaration.Member("_NewEnum", InvokeKind.Method);
            Assert.Equal("VT_UNKNOWN", DeclarationIndex.Scalar(tableDefs.Declaration, newEnumMember.ReturnType));
            nint enumUnknown = 0;
            int hr = TypedCall.Run(tdfDispatch, tableDefs.Declaration, newEnumMember.Slot, null, 0, (nint)(&enumUnknown));
            Assert.Equal(HResults.S_OK, hr);
            Assert.NotEqual((nint)0, enumUnknown);
            Marshal.Release(enumUnknown);
        }
        finally
        {
            Marshal.Release(tdfDispatch);
        }

        DispatchObject t1 = Item(tableDefs, "T1");
        nint t1Dispatch = 0;
        Assert.Equal(HResults.S_OK, t1.QueryInterface(ComIids.IDispatch, &t1Dispatch));
        try
        {
            MemberDecl dateCreated = t1.Declaration.Member("DateCreated", InvokeKind.PropertyGet);
            string retType = DeclarationIndex.Scalar(t1.Declaration, dateCreated.ReturnType);
            if (retType is "VT_DATE" or "VT_R8" or "VT_VARIANT")
            {
                if (retType == "VT_VARIANT")
                {
                    NativeVariant v = default;
                    int hr = TypedCall.Run(t1Dispatch, t1.Declaration, dateCreated.Slot, null, 0, (nint)(&v));
                    Assert.Equal(HResults.S_OK, hr);
                    Assert.Equal((ushort)VarType.Date, v.Vt);
                }
                else
                {
                    double oaDate = 0;
                    int hr = TypedCall.Run(t1Dispatch, t1.Declaration, dateCreated.Slot, null, 0, (nint)(&oaDate));
                    Assert.Equal(HResults.S_OK, hr);
                    Assert.True(oaDate > 0);
                }
            }
        }
        finally
        {
            Marshal.Release(t1Dispatch);
        }
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // BUG-REV-061, BUG-REV-064, BUG-REV-066, BUG-REV-067, BUG-REV-069, BUG-CRB-098
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev061_DeleteField_invalidates_held_field_and_ComplexType_follows_table_lifetime()
    {
        string path = TempPath(".accdb");
        DatabaseObject setup = CreateDaoDatabase(path);
        Ok(Method(setup, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK PRIMARY KEY, DropMe TEXT(20), KeepMe TEXT(20))", 128));
        Ok(Method(setup, "Close"));

        // Reopen shared (exclusive Fields.Delete is not modelled)
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false);

        DispatchObject tdf = Item(Recover<DispatchObject>(Ok(Get(db, "TableDefs"))), "T");
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(tdf, "Fields")));
        DispatchObject droppedField = Item(fields, "DropMe");
        DispatchObject keptField = Item(fields, "KeepMe");
        Assert.Equal("DropMe", TextValue(Ok(Get(droppedField, "Name"))));

        Ok(Method(fields, "Delete", "DropMe"));
        AssertDaoError(Get(droppedField, "Name"), 3420);
        Assert.Equal("KeepMe", TextValue(Ok(Get(keptField, "Name"))));

        // Create ComplexType field on an existing shared table (per Wave45TrackBComTests)
        Ok(Method(db, "Execute", "CREATE TABLE TAttach (ID COUNTER CONSTRAINT PK_TA PRIMARY KEY)", 128));
        Ok(Method(Recover<DispatchObject>(Ok(Get(db, "TableDefs"))), "Refresh"));
        DispatchObject tAttach = Item(Recover<DispatchObject>(Ok(Get(db, "TableDefs"))), "TAttach");
        DispatchObject tAttachFields = Recover<DispatchObject>(Ok(Get(tAttach, "Fields")));
        DispatchObject att = Recover<DispatchObject>(Ok(Method(tAttach, "CreateField", "Att", 101)));
        Ok(Method(tAttachFields, "Append", att));
        Ok(Method(tAttachFields, "Refresh"));
        DispatchObject attDef = Item(tAttachFields, "Att");
        DispatchObject complexType = Recover<DispatchObject>(Ok(Get(attDef, "ComplexType")));
        DispatchObject ctFields = Recover<DispatchObject>(Ok(Get(complexType, "Fields")));
        Assert.True(Int16Value(Ok(Get(ctFields, "Count"))) > 0);
        DispatchObject subField = Item(ctFields, 0);
        Assert.False(string.IsNullOrEmpty(TextValue(Ok(Get(subField, "Name")))));
        // ComplexType sub-fields must not target host TableDef for property mutation (returns 3219).
        AssertDaoError(Put(subField, "DefaultValue", "'x'"), 3219);

        // Dropping TAttach invalidates held ComplexType and its sub-fields with 3420.
        Ok(Method(db, "Execute", "DROP TABLE TAttach", 128));
        Ok(Method(Recover<DispatchObject>(Ok(Get(db, "TableDefs"))), "Refresh"));
        AssertDaoError(Get(complexType, "Fields"), 3420);
        AssertDaoError(Get(subField, "Name"), 3420);

        Ok(Method(db, "Close"));
    }

    [Fact]
    public void BugRev064_BugRev066_BugRev069_ByRef_Bookmark_Move_GetRows_linked_Complex_and_ForwardOnly_AbsPos()
    {
        string backPath = TempPath(".accdb");
        DatabaseObject backDb = CreateDaoDatabase(backPath);
        Ok(Method(backDb, "Execute", "CREATE TABLE Parent (ID LONG CONSTRAINT PK PRIMARY KEY, Tags MEMO)", 128));
        // Append multi-value Tags column via DAO CreateField (109 = dbComplexText)
        DispatchObject backTdf = Item(Recover<DispatchObject>(Ok(Get(backDb, "TableDefs"))), "Parent");
        DispatchObject backFields = Recover<DispatchObject>(Ok(Get(backTdf, "Fields")));
        DispatchObject mv = Recover<DispatchObject>(Ok(Method(backTdf, "CreateField", "MV", 109)));
        Ok(Method(backFields, "Append", mv));
        Ok(Method(backDb, "Close"));

        string frontPath = TempPath(".accdb");
        DatabaseObject frontDb = CreateDaoDatabase(frontPath);
        DispatchObject linked = Recover<DispatchObject>(Ok(Method(frontDb, "CreateTableDef", "LinkedParent")));
        Ok(Put(linked, "Connect", ";DATABASE=" + backPath));
        Ok(Put(linked, "SourceTableName", "Parent"));
        Ok(Method(Recover<DispatchObject>(Ok(Get(frontDb, "TableDefs"))), "Append", linked));

        Ok(Method(frontDb, "Execute", "CREATE TABLE LocalT (ID LONG CONSTRAINT PK PRIMARY KEY, Body MEMO)", 128));
        Ok(Method(frontDb, "Execute", "INSERT INTO LocalT VALUES (1, 'hello-world-chunk')", 128));
        Ok(Method(frontDb, "Execute", "INSERT INTO LocalT VALUES (2, 'second-row')", 128));

        // 1. GetChunk + ByRef SetBookmark / Move / GetRows on Dynaset Recordsets
        DispatchObject tblRs = Recover<DispatchObject>(Ok(Method(frontDb, "OpenRecordset", "LocalT", DbOpenDynaset)));
        DispatchObject tblFields = Recover<DispatchObject>(Ok(Get(tblRs, "Fields")));
        Assert.Equal("hello", TextValue(Ok(Method(Item(tblFields, "Body"), "GetChunk", 0, 5))));

        byte[] bm1 = BytesValueOf(Ok(Get(tblRs, "Bookmark")));
        Ok(Method(tblRs, "MoveNext"));
        nint bmPtr = SafeArrays.Create(VarType.UI1, (0, bm1.Length));
        bm1.CopyTo(new Span<byte>(SafeArrays.ElementPointer(bmPtr, 0), bm1.Length));
        using (OwnedVariant.TakeArray(bmPtr, VarType.UI1))
        {
            nint byRefBm = MakeByRefArg(VarType.Array | VarType.UI1, p => *(nint*)p = bmPtr);
            Ok(tblRs.Run(tblRs.Declaration.Member("Bookmark", InvokeKind.PropertyPut), [byRefBm]));
            Assert.Equal(1, Int32Value(Ok(Get(Item(tblFields, "ID"), "Value"))));

            nint byRefRows = MakeByRefArg(VarType.I4, p => *(int*)p = 1);
            Ok(tblRs.Run(tblRs.Declaration.Member("Move", InvokeKind.Method), [byRefRows, byRefBm]));
            Assert.Equal(2, Int32Value(Ok(Get(Item(tblFields, "ID"), "Value"))));
        }
        Ok(Method(tblRs, "Close"));

        // 2. SelectRecordset: ByRef Bookmark + dbForwardOnly AbsolutePosition -> 3219
        DispatchObject selRs = Recover<DispatchObject>(Ok(Method(frontDb, "OpenRecordset", "SELECT ID, Body FROM LocalT ORDER BY ID", DbOpenDynaset)));
        byte[] selBm1 = BytesValueOf(Ok(Get(selRs, "Bookmark")));
        Ok(Method(selRs, "MoveNext"));
        nint selBmPtr = SafeArrays.Create(VarType.UI1, (0, selBm1.Length));
        selBm1.CopyTo(new Span<byte>(SafeArrays.ElementPointer(selBmPtr, 0), selBm1.Length));
        using (OwnedVariant.TakeArray(selBmPtr, VarType.UI1))
        {
            nint byRefSelBm = MakeByRefArg(VarType.Array | VarType.UI1, p => *(nint*)p = selBmPtr);
            Ok(selRs.Run(selRs.Declaration.Member("Bookmark", InvokeKind.PropertyPut), [byRefSelBm]));
            Assert.Equal(1, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(selRs, "Fields"))), "ID"), "Value"))));
        }
        Ok(Method(selRs, "Close"));

        DispatchObject fwdRs = Recover<DispatchObject>(Ok(Method(frontDb, "OpenRecordset", "SELECT ID FROM LocalT ORDER BY ID", DbOpenSnapshot, 256)));
        AssertDaoError(Put(fwdRs, "AbsolutePosition", 0), 3219);
        Ok(Method(fwdRs, "Close"));

        // 3. Linked complex field (dbComplexText) opens ComplexChildRecordset from backend target session
        DispatchObject lr = Recover<DispatchObject>(Ok(Method(frontDb, "OpenRecordset", "LinkedParent", DbOpenDynaset)));
        Ok(Method(lr, "AddNew"));
        DispatchObject lFlds = Recover<DispatchObject>(Ok(Get(lr, "Fields")));
        Ok(Put(Item(lFlds, "ID"), "Value", 10));
        DispatchObject mvChild = Recover<DispatchObject>(Ok(Get(Item(lFlds, "MV"), "Value")));
        Ok(Method(mvChild, "AddNew"));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(mvChild, "Fields"))), 0), "Value", "tag-a"));
        Ok(Method(mvChild, "Update"));
        Ok(Method(mvChild, "Close"));
        Ok(Method(lr, "Update"));
        Ok(Method(lr, "MoveFirst"));
        DispatchObject mvRead = Recover<DispatchObject>(Ok(Get(Item(lFlds, "MV"), "Value")));
        Assert.Equal("tag-a", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(mvRead, "Fields"))), 0), "Value"))));
        Ok(Method(mvRead, "Close"));
        Ok(Method(lr, "Close"));

        Ok(Method(frontDb, "Close"));
    }

    [Fact]
    public void BugRev067_SelectRecordset_AddNew_preserves_BOF_deleted_current_and_unmatched_join_slot()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20))", 128));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 'a')", 128));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (2, 'b')", 128));

        // 1. AddNew+Update at BOF preserves BOF=True and does not skip base rows
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, V FROM T ORDER BY ID", DbOpenDynaset)));
        Ok(Method(rs, "MovePrevious"));
        Assert.True(BoolValue(Ok(Get(rs, "BOF"))));
        Ok(Method(rs, "AddNew"));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Ok(Put(Item(flds, "ID"), "Value", 3));
        Ok(Put(Item(flds, "V"), "Value", "c"));
        Ok(Method(rs, "Update"));
        Assert.True(BoolValue(Ok(Get(rs, "BOF"))));
        Ok(Method(rs, "MoveNext"));
        Assert.Equal(1, Int32Value(Ok(Get(Item(flds, "ID"), "Value"))));

        // 2. AddNew+Update on deleted current row preserves deleted position before subsequent MoveNext
        Ok(Method(rs, "Delete"));
        Ok(Method(rs, "AddNew"));
        Ok(Put(Item(flds, "ID"), "Value", 4));
        Ok(Put(Item(flds, "V"), "Value", "d"));
        Ok(Method(rs, "Update"));
        AssertDaoError(Get(Item(flds, "ID"), "Value"), 3021);
        Ok(Method(rs, "MoveNext"));
        Assert.Equal(2, Int32Value(Ok(Get(Item(flds, "ID"), "Value"))));
        Ok(Method(rs, "Close"));

        // 3. Unmatched child-only join AddNew+Update (dbInconsistent = 16) leaves slot.Primary null
        Ok(Method(db, "Execute", "CREATE TABLE P (PID LONG CONSTRAINT PK_P PRIMARY KEY, PName TEXT(20))", 128));
        Ok(Method(db, "Execute", "INSERT INTO P VALUES (1, 'P1')", 128));
        Ok(Method(db, "Execute", "CREATE TABLE C (CID LONG CONSTRAINT PK_C PRIMARY KEY, PID LONG, CVal TEXT(20))", 128));

        DispatchObject jrs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT P.PName, C.CID, C.PID, C.CVal FROM P INNER JOIN C ON P.PID = C.PID", DbOpenDynaset, 16)));
        Ok(Method(jrs, "AddNew"));
        DispatchObject jf = Recover<DispatchObject>(Ok(Get(jrs, "Fields")));
        Ok(Put(Item(jf, "CID"), "Value", 10));
        Ok(Put(Item(jf, "PID"), "Value", 999));
        Ok(Put(Item(jf, "CVal"), "Value", "orphan"));
        Ok(Method(jrs, "Update"));
        Ok(Method(jrs, "MoveLast"));
        Assert.True(IsNullValue(Ok(Get(Item(jf, "PName"), "Value"))));
        Assert.Equal("orphan", TextValue(Ok(Get(Item(jf, "CVal"), "Value"))));
        Ok(Method(jrs, "Close"));
        Ok(Method(db, "Close"));
    }

    [Fact]
    public void BugCrb098_NewPassword_flushes_lazy_burst_and_refuses_active_overlay_cleanly()
    {
        string path = TempPath(".mdb");
        DatabaseObject db = CreateDaoDatabase(path, DbVersion40);
        DispatchObject td = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "T")));
        DispatchObject fld = Recover<DispatchObject>(Ok(Method(td, "CreateField", "ID", 4)));
        Ok(Method(Recover<DispatchObject>(Ok(Get(td, "Fields"))), "Append", fld));
        Ok(Method(Recover<DispatchObject>(Ok(Get(db, "TableDefs"))), "Append", td));
        Ok(Method(db, "Close"));

        DBEngineObject eng = CreateDaoEngine();
        WorkspaceObject ws = (WorkspaceObject)Item(Recover<DispatchObject>(Ok(Get(eng, "Workspaces"))), 0);
        DatabaseObject excl = Recover<DatabaseObject>(Ok(Method(ws, "OpenDatabase", path, true, false)));
        _DatabasesAddForCleanup(excl);

        // Inside BeginTrans with uncommitted writes: refuses cleanly with NotModelled.NewPasswordInTransaction
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(excl, "Execute", "INSERT INTO T VALUES (1)", 128));
        Failure inTxn = Fail(Method(excl, "NewPassword", "", "pw1"));
        Assert.StartsWith("NotModelled.NewPasswordInTransaction", inTxn.Description, StringComparison.Ordinal);
        Ok(Method(ws, "Rollback"));

        // After settling, NewPassword succeeds cleanly on MDB
        Ok(Method(excl, "NewPassword", "", "pw1"));
        Ok(Method(excl, "Close"));

        DatabaseObject reopened = Recover<DatabaseObject>(Ok(Method(ws, "OpenDatabase", path, true, false, ";PWD=pw1")));
        _DatabasesAddForCleanup(reopened);
        Ok(Method(reopened, "Close"));
    }

    private void _DatabasesAddForCleanup(DatabaseObject db)
    {
        _openedDatabases.Add(db);
    }

    // -------------------------------------------------------------------------
    // BUG-CRB-099: Cross-engine 3260 invalidation, multi-workspace watcher key, overlay CHECK
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb099_Ado_observes_Dao_commit_after_3260_and_sibling_workspace_does_not_wipe_watcher()
    {
        string path = TempPath(".accdb");
        DatabaseObject setup = CreateDaoDatabase(path);
        Ok(Method(setup, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG)", 128));
        Ok(Method(setup, "Execute", "INSERT INTO T VALUES (1, 10)", 128));
        Ok(Method(setup, "Close"));

        DBEngineObject eng = CreateDaoEngine();
        WorkspaceObject ws1 = Recover<WorkspaceObject>(Ok(Method(eng, "CreateWorkspace", "W1", "Admin", "")));
        WorkspaceObject ws2 = Recover<WorkspaceObject>(Ok(Method(eng, "CreateWorkspace", "W2", "Admin", "")));
        DatabaseObject db1 = Recover<DatabaseObject>(Ok(Method(ws1, "OpenDatabase", path, false, false)));
        DatabaseObject db2 = Recover<DatabaseObject>(Ok(Method(ws2, "OpenDatabase", path, false, false)));
        AdoConnectionObject cn = OpenAceConnection(path);

        // Warm T's page in ADO's PageCache
        AdoRecordsetObject warm = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "SELECT V FROM T WHERE ID = 1")));
        Assert.Equal(10, ReadAdoRows(warm)[0]["V"]);
        Ok(Method(warm, "Close"));

        // ws1 edits row 1 (locks page)
        Ok(Method(ws1, "BeginTrans"));
        Ok(Method(db1, "Execute", "UPDATE T SET V = 99 WHERE ID = 1", 128));

        // ADO collides with ws1 -> must fail 3260 AND register watcher keyed by ws1's LockerId
        Failure adoLock = Fail(Method(cn, "Execute", "UPDATE T SET V = 50 WHERE ID = 1"));
        Assert.NotNull(adoLock.Description);

        // Sibling ws2 settles an empty transaction on the same pooled session -> must NOT wipe ws1's conflict watcher!
        Ok(Method(ws2, "BeginTrans"));
        Ok(Method(ws2, "CommitTrans"));

        // ws1 commits -> ADO must evict conflict-invalidated page and see V = 99
        Ok(Method(ws1, "CommitTrans"));
        AdoRecordsetObject after = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "SELECT V FROM T WHERE ID = 1")));
        Assert.Equal(99, ReadAdoRows(after)[0]["V"]);
        Ok(Method(after, "Close"));

        Ok(Method(cn, "Close"));
        Ok(Method(db2, "Close"));
        Ok(Method(db1, "Close"));
        Ok(Method(ws2, "Close"));
        Ok(Method(ws1, "Close"));
    }

    [Fact]
    public void BugCrb099_AdoOpenSession_reads_overlay_Blob_and_CheckConstraints_inside_BeginTrans()
    {
        string path = TempPath(".accdb");
        DatabaseObject setup = CreateDaoDatabase(path);
        Ok(Method(setup, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        Ok(Method(cn, "BeginTrans"));
        Ok(Method(cn, "Execute", "CREATE TABLE TOverlay (ID LONG CONSTRAINT PK_TO PRIMARY KEY, V LONG NOT NULL)"));
        // Inside BeginTrans, inserting into newly created TOverlay compiles EditContext over overlay Blob + CheckConstraints
        Failure nullRequired = Fail(Method(cn, "Execute", "INSERT INTO TOverlay (ID) VALUES (1)"));
        Assert.NotEqual(HResults.S_OK, nullRequired.Scode);
        Ok(Method(cn, "Execute", "INSERT INTO TOverlay VALUES (1, 42)"));
        Ok(Method(cn, "CommitTrans"));

        AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "SELECT V FROM TOverlay WHERE ID = 1")));
        Assert.Equal(42, ReadAdoRows(rs)[0]["V"]);
        Ok(Method(rs, "Close"));
        Ok(Method(cn, "Close"));
    }

    // -------------------------------------------------------------------------
    // Part B (r-q75-lab-ready-gate): COM-layer closures
    // -------------------------------------------------------------------------

    [Fact]
    public void Rq75_BugSmp076_079_Ado_FilterFetchedRecords_UpdateBatchAffectGroup_and_FilterAffectedRecords()
    {
        string path = TempPath(".accdb");
        DatabaseObject setup = CreateDaoDatabase(path);
        Ok(Method(setup, "Execute", "CREATE TABLE P (Id LONG CONSTRAINT PK_P PRIMARY KEY, PName TEXT(20), City TEXT(20))", 128));
        Ok(Method(setup, "Execute", "INSERT INTO P VALUES (1, 'Alice', 'Paris')", 128));
        Ok(Method(setup, "Execute", "INSERT INTO P VALUES (2, 'Bob', 'Lyon')", 128));
        Ok(Method(setup, "Execute", "INSERT INTO P VALUES (5, 'Eve', 'Rome')", 128));
        Ok(Method(setup, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", 3));
        Ok(Method(rs, "Open", "SELECT Id, PName, City FROM P ORDER BY Id", cn, 3, 4, 1));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));

        Ok(Put(Item(flds, "City"), "Value", "Nice"));
        Ok(Method(rs, "MoveNext"));
        Ok(Put(Item(flds, "City"), "Value", "Marseille"));
        Ok(Method(rs, "Update"));

        // r-q75 f3a72f48de.a1 calls 128-137: Filter = 1 -> Filter = 3 -> UpdateBatch(2) -> Filter = 2
        Ok(Put(rs, "Filter", 1)); // adFilterPendingRecords
        Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));
        Ok(Put(rs, "Filter", 3)); // adFilterFetchedRecords
        Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));
        Ok(Method(rs, "UpdateBatch", 2)); // adAffectGroup
        Ok(Put(rs, "Filter", 2)); // adFilterAffectedRecords
        Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));

        Ok(Put(rs, "Filter", 0)); // adFilterNone resets AffectedGroup
        Assert.Equal(3, Int32Value(Ok(Get(rs, "RecordCount"))));
        Ok(Put(rs, "Filter", 2));
        Assert.Equal(0, Int32Value(Ok(Get(rs, "RecordCount"))));

        // Under Filter=0 (no string filter), Filter=3 captures CurrentRow (1 row); deleting it and calling
        // UpdateBatch(2) must drop the Purged row out of the Filter=3 view on sync.
        Ok(Put(rs, "Filter", 0));
        Ok(Put(rs, "Filter", 3));
        Assert.Equal(1, Int32Value(Ok(Get(rs, "RecordCount"))));
        Ok(Method(rs, "Delete"));
        Ok(Method(rs, "UpdateBatch", 2));
        Assert.Equal(0, Int32Value(Ok(Get(rs, "RecordCount"))));

        Ok(Method(rs, "Close"));
        Ok(Method(cn, "Close"));
    }

    [Fact]
    public void Rq75_BugSmp052_Dao_LeftJoin_FindFirst_and_AddNew_non_null_child_key()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE P (Id LONG CONSTRAINT PK_P PRIMARY KEY, PName TEXT(20), City TEXT(20))", 128));
        Ok(Method(db, "Execute", "INSERT INTO P VALUES (1, 'Alice', 'Paris')", 128));
        Ok(Method(db, "Execute", "INSERT INTO P VALUES (2, 'Bob', 'Lyon')", 128));
        Ok(Method(db, "Execute", "INSERT INTO P VALUES (5, 'Eve', 'Rome')", 128));
        Ok(Method(db, "Execute", "CREATE TABLE C (Id COUNTER CONSTRAINT PK_C PRIMARY KEY, PId LONG, Val DOUBLE)", 128));
        Ok(Method(db, "Execute", "INSERT INTO C (PId, Val) VALUES (1, 4.0)", 128));
        Ok(Method(db, "Execute", "INSERT INTO C (PId, Val) VALUES (1, 6.5)", 128));
        Ok(Method(db, "Execute", "INSERT INTO C (PId, Val) VALUES (2, 7.5)", 128));

        // r-q75 f3a72f48de.a1 calls 69-90
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset",
            "SELECT P.Id, P.PName, P.City, C.Id AS CId, C.PId AS CPId, C.Val FROM P LEFT JOIN C ON P.Id = C.PId ORDER BY P.Id, C.Id",
            DbOpenDynaset)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Ok(Method(rs, "FindFirst", "Id = 5"));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(5, Int32Value(Ok(Get(Item(flds, "Id"), "Value"))));
        Assert.Equal("Eve", TextValue(Ok(Get(Item(flds, "PName"), "Value"))));
        Assert.True(IsNullValue(Ok(Get(Item(flds, "CId"), "Value"))));

        Ok(Method(rs, "AddNew"));
        Ok(Put(Item(flds, "CPId"), "Value", 5));
        Ok(Put(Item(flds, "Val"), "Value", 42.5));
        Ok(Method(rs, "Update"));
        Ok(Method(rs, "MoveLast"));
        Assert.Equal(5, Int32Value(Ok(Get(Item(flds, "Id"), "Value"))));
        Assert.Equal("Eve", TextValue(Ok(Get(Item(flds, "PName"), "Value"))));
        Assert.Equal(4, Int32Value(Ok(Get(Item(flds, "CId"), "Value"))));
        Assert.Equal(42.5, DoubleValue(Ok(Get(Item(flds, "Val"), "Value"))));

        Ok(Method(rs, "Close"));
        Ok(Method(db, "Close"));
    }

    [Fact]
    public void Rq75_BugSmp073_Mdb_SelectDynaset_CancelUpdate_without_edit_fails_3020()
    {
        string path = TempPath(".mdb");
        DatabaseObject db = CreateDaoDatabase(path, DbVersion40);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, S TEXT(20))", 128));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 'a')", 128));

        // r-q75 1ca78a405e.a1 call 49
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, S FROM T ORDER BY ID", DbOpenDynaset)));
        AssertDaoError(Method(rs, "CancelUpdate"), 3020);
        Ok(Method(rs, "Close"));
        Ok(Method(db, "Close"));
    }
}
