using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 121 Track 2 regression tests for:
/// <list type="bullet">
///   <item><c>BUG-CRB-090</c>: parent-staged <c>ComplexChildRecordsetObject</c> mutations (zero disk writes on
///     <c>CancelUpdate</c>, failed parent <c>Update</c>, or <c>Close</c>; no next-<c>AddNew</c> FK collision),
///     dynamic complex FK resolution/allocation when child opens before parent <c>Edit</c> on a Null-FK row,
///     and draft <c>NewTableDefObject</c>/<c>NewFieldObject</c> <c>Properties</c> refcount teardown, post-attach
///     forwarding, and <c>SetType</c> <c>Size</c> updates.</item>
///   <item><c>BUG-CRB-096</c>: <c>SelectFieldObject.ReadValue</c> complex column on <c>IsOnAddedRow</c>,
///     <c>SelectRecordsetObject.GetRows</c> over base + deleted + appended rows, <c>SqlResults.CopyByteArray</c>
///     0-byte 1-D <c>VT_ARRAY|VT_UI1</c>, and <c>RecordsetObject.Clone</c>/<c>Requery</c> live
///     <c>PrivateOverlay</c> extent growth.</item>
///   <item><c>BUG-CRB-072</c> item 2: <c>ComSqlDatabase.OpenComplexFlatTable</c> linked backend routing with
///     page-ID collision safety and <c>SelectSourceDatabase</c> <c>dbOpenSnapshot</c>/<c>dbOpenForwardOnly</c>
///     linked overlay snapshot isolation.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave121ComComplexSelectLinkedTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;
    private const int DbOpenTable = 1;
    private const int DbOpenDynaset = 2;
    private const int DbOpenSnapshot = 4;
    private const int DbOpenForwardOnly = 8;

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w121-t2-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if ((VarType)v->Vt == VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free((void*)cell);
        }
        try
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of temp folder.
        }
    }

    private string TempPath(string name) => Path.Combine(_dir, name);

    private DBEngineObject CreateEngine(ulong token = 0xDA0_1212)
    {
        nint engine;
        var binding = new HostBinding(token, Standalone: true, 0, 0, 0, 0, 0);
        Assert.Equal(0, DBEngineObject.Create(binding, 0, NativeRoute.IidIDispatch, &engine));
        _held.Add(engine);
        DBEngineObject obj = ComObject.Recover<DBEngineObject>(engine);
        _ptrs[obj] = engine;
        return obj;
    }

    private DatabaseObject CreateDatabase(DBEngineObject engine, string path) =>
        As<DatabaseObject>(Method(engine, "CreateDatabase", path, DbLangGeneral, DbVersion120));

    private DatabaseObject OpenDatabase(DBEngineObject engine, string path, bool readOnly = false) =>
        As<DatabaseObject>(Method(engine, "OpenDatabase", path, false, readOnly));

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case null:
                v->Vt = (ushort)VarType.Error;
                v->Int64 = HResults.DISP_E_PARAMNOTFOUND;
                break;
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = (uint)i;
                break;
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? 0xFFFF : 0;
                break;
            case string text:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(text);
                break;
            case DBNull:
                v->Vt = (ushort)VarType.Null;
                break;
            case DispatchObject obj:
                nint ptr = _ptrs[obj];
                Marshal.AddRef(ptr);
                _held.Add(ptr);
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = ptr;
                break;
            default:
                throw new InvalidOperationException($"Unsupported arg type {value.GetType()}");
        }
        _cells.Add((nint)v);
        return (nint)v;
    }

    private CallResult Get(DispatchObject target, string member, params object?[] args) =>
        target.Run(target.Declaration.Member(member, InvokeKind.PropertyGet), [.. args.Select(Arg)]);

    private CallResult Put(DispatchObject target, string member, params object?[] args) =>
        target.Run(target.Declaration.Member(member, InvokeKind.PropertyPut), [.. args.Select(Arg)]);

    private CallResult Method(DispatchObject target, string member, params object?[] args) =>
        target.Run(target.Declaration.Member(member, InvokeKind.Method), [.. args.Select(Arg)]);

    private T As<T>(CallResult r) where T : ComObject
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        nint ptr = r.OwnsScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        _held.Add(ptr);
        T obj = ComObject.Recover<T>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private static (T Obj, nint Ptr) TakeUnowned<T>(CallResult r) where T : ComObject
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        nint ptr = r.OwnsScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        return (ComObject.Recover<T>(ptr), ptr);
    }

    private static void Ok(CallResult r)
    {
        try
        {
            Assert.True(r.Failure is null, r.Failure?.Description);
        }
        finally
        {
            r.ReleaseUntaken();
            r.Value?.Dispose();
        }
    }

    private static Failure Fail(CallResult r)
    {
        try
        {
            Assert.NotNull(r.Failure);
            return r.Failure!;
        }
        finally
        {
            r.ReleaseUntaken();
            r.Value?.Dispose();
        }
    }

    private static void AssertDaoError(CallResult r, int expectedNumber)
    {
        Failure f = Fail(r);
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(expectedNumber, f.Number);
    }

    private static int IntValue(CallResult r)
    {
        try
        {
            Assert.True(r.Failure is null, r.Failure?.Description);
            NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
            return (VarType)v.Vt switch
            {
                VarType.I2 => (short)v.Int64,
                VarType.I4 => (int)v.Int64,
                _ => throw new InvalidOperationException($"Expected integer, got {(VarType)v.Vt}"),
            };
        }
        finally
        {
            r.ReleaseUntaken();
            r.Value?.Dispose();
        }
    }

    private static bool BoolValue(CallResult r)
    {
        try
        {
            Assert.True(r.Failure is null, r.Failure?.Description);
            NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
            return (short)v.Int64 != 0;
        }
        finally
        {
            r.ReleaseUntaken();
            r.Value?.Dispose();
        }
    }

    private static string TextValue(CallResult r)
    {
        try
        {
            Assert.True(r.Failure is null, r.Failure?.Description);
            NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
            Assert.Equal(VarType.Bstr, (VarType)v.Vt);
            return Bstrs.Chars(v.Pointer).ToString();
        }
        finally
        {
            r.ReleaseUntaken();
            r.Value?.Dispose();
        }
    }

    private DispatchObject FieldObj(DispatchObject rs, string name) =>
        As<DispatchObject>(Get(As<DispatchObject>(Get(rs, "Fields")), "Item", name));

    private DispatchObject Item(DispatchObject collection, object key) =>
        As<DispatchObject>(Get(collection, "Item", key));

    private List<string> ReadChildValues(DispatchObject parentRs, string complexFieldName)
    {
        DispatchObject child = As<DispatchObject>(Get(FieldObj(parentRs, complexFieldName), "Value"));
        var values = new List<string>();
        while (!BoolValue(Get(child, "EOF")))
        {
            values.Add(TextValue(Get(FieldObj(child, "Value"), "Value")));
            Ok(Method(child, "MoveNext"));
        }
        Ok(Method(child, "Close"));
        return values;
    }

    private static string Sha256Hex(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    // -------------------------------------------------------------------------
    // 1. BUG-CRB-090 — Parent-staged ComplexChildRecordsetObject mutations
    // -------------------------------------------------------------------------

    [Fact]
    public void Target1_ComplexChildStagedMutations_ZeroDiskWritesOnCancelFailedUpdateClose_NoNextAddNewFkCollision()
    {
        // evidence/r-cplx-rebuild/edit-parent-update-vs-cancel, edit-parent-addnew-counter, edit-child-edit-delete:
        // Child AddNew/Edit/Delete during an active parent AddNew/Edit must stage in memory, commit atomically
        // on parent Update(), and discard with zero disk writes on parent CancelUpdate(), failed parent Update()
        // (3314 Required), or parent Close(), never leaking orphaned flat rows into the next AddNew FK ID.
        string path = TempPath("w121-staged-cplx.accdb");
        DBEngineObject eng = CreateEngine(0xDA0_1211);
        DatabaseObject db = CreateDatabase(eng, path);

        Ok(Method(db, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, Name TEXT(20) NOT NULL)", DbFailOnError));
        DispatchObject tdfs = As<DispatchObject>(Get(db, "TableDefs"));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject td = Item(tdfs, "T");
        Ok(Method(As<DispatchObject>(Get(td, "Fields")), "Append",
            As<DispatchObject>(Method(td, "CreateField", "Tags", 109, 20))));
        Ok(Method(db, "Execute", "INSERT INTO T (Name) VALUES ('p1')", DbFailOnError));

        // Seed initial child value ('alpha') on p1 and close to establish a clean baseline image.
        {
            SelectRecordsetObject seedRs = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p1'", DbOpenDynaset));
            Ok(Method(seedRs, "Edit"));
            DispatchObject seedChild = As<DispatchObject>(Get(FieldObj(seedRs, "Tags"), "Value"));
            Ok(Method(seedChild, "AddNew"));
            Ok(Put(FieldObj(seedChild, "Value"), "Value", "alpha"));
            Ok(Method(seedChild, "Update"));
            Ok(Method(seedRs, "Update"));
            AssertDaoError(Get(seedChild, "RecordCount"), 3420);
            Ok(Method(seedRs, "Close"));
            Ok(Method(db, "Close"));
        }

        string baselineHash = Sha256Hex(path);

        // 1A: Depth-0 parent Edit -> child AddNew/Edit/Delete -> parent CancelUpdate writes ZERO bytes to disk.
        db = OpenDatabase(eng, path);
        SelectRecordsetObject rs = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT * FROM T ORDER BY ID", DbOpenDynaset));
        Ok(Method(rs, "Edit"));
        DispatchObject chCancel = As<DispatchObject>(Get(FieldObj(rs, "Tags"), "Value"));
        Ok(Method(chCancel, "AddNew"));
        Ok(Put(FieldObj(chCancel, "Value"), "Value", "staged-cancel"));
        Ok(Method(chCancel, "Update"));
        Assert.Equal(2, IntValue(Get(chCancel, "RecordCount")));
        Assert.Equal("alpha", TextValue(Get(FieldObj(chCancel, "Value"), "Value")));
        Ok(Method(chCancel, "Edit"));
        Ok(Put(FieldObj(chCancel, "Value"), "Value", "alpha-edited"));
        Ok(Method(chCancel, "Update"));
        Assert.Equal("alpha-edited", TextValue(Get(FieldObj(chCancel, "Value"), "Value")));
        Ok(Method(chCancel, "Delete"));
        Assert.Equal(1, IntValue(Get(chCancel, "RecordCount")));
        // Still zero bytes written to disk while staged!
        Assert.Equal(baselineHash, Sha256Hex(path));
        Ok(Method(rs, "CancelUpdate"));
        AssertDaoError(Get(chCancel, "RecordCount"), 3420);
        AssertDaoError(Method(chCancel, "Close"), 3420);
        Assert.Equal(baselineHash, Sha256Hex(path));

        // 1B: Parent Close() while child mutations are staged discards with zero disk writes.
        Ok(Method(rs, "Edit"));
        DispatchObject chClose = As<DispatchObject>(Get(FieldObj(rs, "Tags"), "Value"));
        Ok(Method(chClose, "AddNew"));
        Ok(Put(FieldObj(chClose, "Value"), "Value", "discard-on-close"));
        Ok(Method(chClose, "Update"));
        Assert.Equal(2, IntValue(Get(chClose, "RecordCount")));
        Ok(Method(rs, "Close"));
        AssertDaoError(Get(chClose, "RecordCount"), 3420);
        Assert.Equal(baselineHash, Sha256Hex(path));

        // 1C: Failed parent AddNew Update (3314 Required Name missing) -> CancelUpdate -> next AddNew does NOT inherit orphaned child rows!
        rs = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT * FROM T ORDER BY ID", DbOpenDynaset));
        Ok(Method(rs, "AddNew"));
        DispatchObject chOrphan = As<DispatchObject>(Get(FieldObj(rs, "Tags"), "Value"));
        Ok(Method(chOrphan, "AddNew"));
        Ok(Put(FieldObj(chOrphan, "Value"), "Value", "orphan-candidate"));
        Ok(Method(chOrphan, "Update"));
        Assert.Equal(1, IntValue(Get(chOrphan, "RecordCount")));
        Assert.False(BoolValue(Get(chOrphan, "BOF")));
        Assert.True(BoolValue(Get(chOrphan, "EOF")));
        AssertDaoError(Method(rs, "Update"), 3314);
        Ok(Method(rs, "CancelUpdate"));
        AssertDaoError(Get(chOrphan, "RecordCount"), 3420);

        // Next AddNew allocates the same next complex FK ID cleanly with zero orphaned values.
        Ok(Method(rs, "AddNew"));
        Ok(Put(FieldObj(rs, "Name"), "Value", "p2"));
        DispatchObject chClean = As<DispatchObject>(Get(FieldObj(rs, "Tags"), "Value"));
        Ok(Method(chClean, "AddNew"));
        Ok(Put(FieldObj(chClean, "Value"), "Value", "fresh-tag"));
        Ok(Method(chClean, "Update"));
        Ok(Method(rs, "Update"));

        // Retry after failed Update (fix Required Name and call Update again) commits staged child row!
        Ok(Method(rs, "AddNew"));
        DispatchObject chRetry = As<DispatchObject>(Get(FieldObj(rs, "Tags"), "Value"));
        Ok(Method(chRetry, "AddNew"));
        Ok(Put(FieldObj(chRetry, "Value"), "Value", "retry-tag"));
        Ok(Method(chRetry, "Update"));
        AssertDaoError(Method(rs, "Update"), 3314);
        Ok(Put(FieldObj(rs, "Name"), "Value", "p3"));
        Ok(Method(rs, "Update"));
        Ok(Method(rs, "Close"));

        // 1D: In-transaction opened recordset: parent CancelUpdate discards staged child mutations before CommitTrans.
        DispatchObject ws = Item(As<DispatchObject>(Get(eng, "Workspaces")), 0);
        Ok(Method(ws, "BeginTrans"));
        SelectRecordsetObject rsTxn = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p1'", DbOpenDynaset));
        Ok(Method(rsTxn, "Edit"));
        DispatchObject chTxnCancel = As<DispatchObject>(Get(FieldObj(rsTxn, "Tags"), "Value"));
        Ok(Method(chTxnCancel, "AddNew"));
        Ok(Put(FieldObj(chTxnCancel, "Value"), "Value", "txn-canceled"));
        Ok(Method(chTxnCancel, "Update"));
        Ok(Method(rsTxn, "CancelUpdate"));
        Ok(Method(rsTxn, "Close"));
        Ok(Method(ws, "CommitTrans"));

        // Verify persisted state across all rows!
        SelectRecordsetObject verify = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT * FROM T ORDER BY ID", DbOpenDynaset));
        Assert.Equal("p1", TextValue(Get(FieldObj(verify, "Name"), "Value")));
        Assert.Equal(["alpha"], ReadChildValues(verify, "Tags"));
        Ok(Method(verify, "MoveNext"));
        Assert.Equal("p2", TextValue(Get(FieldObj(verify, "Name"), "Value")));
        Assert.Equal(["fresh-tag"], ReadChildValues(verify, "Tags"));
        Ok(Method(verify, "MoveNext"));
        Assert.Equal("p3", TextValue(Get(FieldObj(verify, "Name"), "Value")));
        Assert.Equal(["retry-tag"], ReadChildValues(verify, "Tags"));
        Ok(Method(verify, "Close"));
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // 2. BUG-CRB-090 — Dynamic _parentFkId resolution when opened before Edit on Null-FK row
    // -------------------------------------------------------------------------

    [Fact]
    public void Target2_ComplexChildDynamicParentFk_OpenedBeforeEditOnNullFkRow_AllocatesCleanly()
    {
        // BUG-CRB-090: opening childRs = parentRs.Fields("Tags").Value on an existing Null-FK row
        // BEFORE parentRs.Edit() must dynamically allocate the FK via EnsureComplexColumnId when
        // childRs.AddNew() runs during parentRs.Edit(), while preserving 3852/3027/3420 guards.
        string path = TempPath("w121-dynamic-fk.accdb");
        DBEngineObject eng = CreateEngine(0xDA0_1212);
        DatabaseObject db = CreateDatabase(eng, path);

        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, Name TEXT(20))", DbFailOnError));
        DispatchObject tdfs = As<DispatchObject>(Get(db, "TableDefs"));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject td = Item(tdfs, "T");
        Ok(Method(As<DispatchObject>(Get(td, "Fields")), "Append",
            As<DispatchObject>(Method(td, "CreateField", "Tags", 109, 20))));
        Ok(Method(db, "Execute", "INSERT INTO T (ID, Name) VALUES (1, 'sel-null')", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO T (ID, Name) VALUES (2, 'tbl-null')", DbFailOnError));

        // Case A: SelectRecordsetObject (dynaset SELECT)
        SelectRecordsetObject selRs = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT * FROM T WHERE ID = 1", DbOpenDynaset));
        DispatchObject selChild = As<DispatchObject>(Get(FieldObj(selRs, "Tags"), "Value"));
        Assert.Equal(0, IntValue(Get(selChild, "RecordCount")));
        Assert.True(BoolValue(Get(selChild, "BOF")));
        Assert.True(BoolValue(Get(selChild, "EOF")));
        // Without parent Edit -> 3852
        AssertDaoError(Method(selChild, "AddNew"), 3852);
        // Enter parent Edit AFTER opening selChild -> dynamic FK allocation succeeds (no false 3021)!
        Ok(Method(selRs, "Edit"));
        Ok(Method(selChild, "AddNew"));
        Ok(Put(FieldObj(selChild, "Value"), "Value", "late-sel"));
        Ok(Method(selChild, "Update"));
        Ok(Method(selRs, "Update"));
        AssertDaoError(Get(selChild, "RecordCount"), 3420);
        Ok(Method(selRs, "Close"));

        // Case B: RecordsetObject (table dynaset)
        RecordsetObject tblRs = As<RecordsetObject>(Method(db, "OpenRecordset", "T", DbOpenDynaset));
        Ok(Method(tblRs, "MoveLast"));
        Assert.Equal(2, IntValue(Get(FieldObj(tblRs, "ID"), "Value")));
        DispatchObject tblChild = As<DispatchObject>(Get(FieldObj(tblRs, "Tags"), "Value"));
        Assert.Equal(0, IntValue(Get(tblChild, "RecordCount")));
        AssertDaoError(Method(tblChild, "AddNew"), 3852);
        Ok(Method(tblRs, "Edit"));
        Ok(Method(tblChild, "AddNew"));
        Ok(Put(FieldObj(tblChild, "Value"), "Value", "late-tbl"));
        Ok(Method(tblChild, "Update"));
        Ok(Method(tblRs, "Update"));
        AssertDaoError(Get(tblChild, "RecordCount"), 3420);
        Ok(Method(tblRs, "Close"));

        // Case C: Multiple child recordset handles & Clone() on the same column during a parent Edit
        // share canonical staged slots (duplicate detection across handles + Clone Delete prevents flush).
        SelectRecordsetObject multiRs = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT * FROM T WHERE ID = 1", DbOpenDynaset));
        DispatchObject h1 = As<DispatchObject>(Get(FieldObj(multiRs, "Tags"), "Value"));
        DispatchObject h2 = As<DispatchObject>(Get(FieldObj(multiRs, "Tags"), "Value"));
        Ok(Method(multiRs, "Edit"));
        Ok(Method(h1, "AddNew"));
        Ok(Put(FieldObj(h1, "Value"), "Value", "shared-new"));
        Ok(Method(h1, "Update"));
        // Second handle detects duplicate staged by h1 immediately (DAO 3820).
        Ok(Method(h2, "AddNew"));
        Ok(Put(FieldObj(h2, "Value"), "Value", "shared-new"));
        AssertDaoError(Method(h2, "Update"), 3820);
        Ok(Method(h2, "CancelUpdate"));
        // Deleting the persisted 'late-sel' row via h2 removes it from the shared stage;
        // Clone() deleting 'shared-new' also removes the staged insert cleanly.
        Ok(Method(h2, "MoveFirst"));
        Assert.Equal("late-sel", TextValue(Get(FieldObj(h2, "Value"), "Value")));
        Ok(Method(h2, "Delete"));
        Ok(Method(h1, "AddNew"));
        Ok(Put(FieldObj(h1, "Value"), "Value", "kept-after-multi"));
        Ok(Method(h1, "Update"));
        DispatchObject h1Clone = As<DispatchObject>(Method(h1, "Clone"));
        Ok(Method(h1Clone, "MoveFirst"));
        Assert.Equal("shared-new", TextValue(Get(FieldObj(h1Clone, "Value"), "Value")));
        Ok(Method(h1Clone, "Delete"));
        Ok(Method(h1Clone, "Close"));
        Ok(Method(multiRs, "Update"));
        Ok(Method(multiRs, "Close"));

        // Case D: Read-only snapshot parent still refuses child AddNew with 3027
        SelectRecordsetObject snapRs = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT * FROM T ORDER BY ID", DbOpenSnapshot));
        DispatchObject snapChild = As<DispatchObject>(Get(FieldObj(snapRs, "Tags"), "Value"));
        AssertDaoError(Method(snapChild, "AddNew"), 3027);
        Ok(Method(snapChild, "Close"));
        Assert.Equal(["kept-after-multi"], ReadChildValues(snapRs, "Tags"));
        Ok(Method(snapRs, "MoveNext"));
        Assert.Equal(["late-tbl"], ReadChildValues(snapRs, "Tags"));
        Ok(Method(snapRs, "Close"));
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // 3. BUG-CRB-090 — Draft NewTableDef/NewField Properties refcount, post-attach forwarding, and SetType Size
    // -------------------------------------------------------------------------

    [Fact]
    public void Target3_DraftTableDefAndField_PropertiesNoRefCycle_PostAttachForwarding_AndSetTypeSize()
    {
        // BUG-CRB-090:
        // (a) Releasing draft NewTableDefObject / NewFieldObject after retrieving Properties reaches refcount 0
        //     with zero COM cycles and invalidates held Properties/Property wrappers to 3420.
        // (b) Properties obtained before TableDefs.Append / Fields.Append forward cleanly to the attached
        //     TableDef/Field Properties after Attach (Append, Count, Item, Value).
        // (c) NewFieldObject.SetType updates Size to recorded defaults (dbLong -> 4, dbText -> 0 persisted as 255).
        string path = TempPath("w121-draft-props.accdb");
        DBEngineObject eng = CreateEngine(0xDA0_1213);
        DatabaseObject created = CreateDatabase(eng, path);
        Ok(Method(created, "Close"));
        // Reopen non-exclusively so multi-field DAO TableDefs.Append uses the recorded shared-session DDL path.
        DatabaseObject db = OpenDatabase(eng, path, readOnly: false);

        // 3A: Zero COM reference cycles on draft NewTableDefObject & NewFieldObject + Properties.
        {
            (NewTableDefObject draftTd, nint draftTdPtr) = TakeUnowned<NewTableDefObject>(Method(db, "CreateTableDef", "UnappendedT"));
            (DispatchObject tdProps, nint tdPropsPtr) = TakeUnowned<DispatchObject>(Get(draftTd, "Properties"));
            (DispatchObject tdNameProp, nint tdNamePropPtr) = TakeUnowned<DispatchObject>(Get(tdProps, "Item", "Name"));
            Assert.Equal("UnappendedT", TextValue(Get(tdNameProp, "Value")));

            (NewFieldObject draftFld, nint draftFldPtr) = TakeUnowned<NewFieldObject>(Method(draftTd, "CreateField", "UnappendedF", 4));
            (DispatchObject fldProps, nint fldPropsPtr) = TakeUnowned<DispatchObject>(Get(draftFld, "Properties"));
            (DispatchObject fldNameProp, nint fldNamePropPtr) = TakeUnowned<DispatchObject>(Get(fldProps, "Item", "Name"));
            Assert.Equal("UnappendedF", TextValue(Get(fldNameProp, "Value")));

            Assert.Equal(0, Marshal.Release(draftFldPtr));
            AssertDaoError(Get(fldProps, "Count"), 3420);
            AssertDaoError(Get(fldNameProp, "Value"), 3420);
            Assert.Equal(0, Marshal.Release(fldNamePropPtr));
            Assert.Equal(0, Marshal.Release(fldPropsPtr));

            Assert.Equal(0, Marshal.Release(draftTdPtr));
            AssertDaoError(Get(tdProps, "Count"), 3420);
            AssertDaoError(Get(tdNameProp, "Value"), 3420);
            Assert.Equal(0, Marshal.Release(tdNamePropPtr));
            Assert.Equal(0, Marshal.Release(tdPropsPtr));
        }

        // 3B + 3C: SetType Size updates + pre-attach Properties forwarding across TableDefs.Append & Fields.Append.
        NewTableDefObject td = As<NewTableDefObject>(Method(db, "CreateTableDef", "AttachedT"));
        DispatchObject preTdProps = As<DispatchObject>(Get(td, "Properties"));
        DispatchObject tdUserProp = As<DispatchObject>(Method(td, "CreateProperty", "TagProp", 10, "td-val"));
        // Detached Append still fails 3219 from DAO.Properties (evidence/r-q51-codecs-props-compact/prop-errors-accdb call 168).
        Failure detachedTdAppend = Fail(Method(preTdProps, "Append", tdUserProp));
        Assert.Equal(3219, detachedTdAppend.Number);
        Assert.Equal("DAO.Properties", detachedTdAppend.Source);

        // SetType transitions on draft fields:
        // (1) omitted Type=0, Size=0 -> Type=dbLong (4) => Size=4
        NewFieldObject fId = As<NewFieldObject>(Method(td, "CreateField", "ID"));
        Assert.Equal(0, IntValue(Get(fId, "Type")));
        Assert.Equal(0, IntValue(Get(fId, "Size")));
        Ok(Put(fId, "Type", 4));
        Assert.Equal(4, IntValue(Get(fId, "Type")));
        Assert.Equal(4, IntValue(Get(fId, "Size")));

        // (2) dbLong (Type=4, Size=4) -> Type=dbText (10) => Size=0 (persisted as 255 on Append, NOT stale 4!)
        NewFieldObject fTxt = As<NewFieldObject>(Method(td, "CreateField", "Title", 4));
        DispatchObject preFldProps = As<DispatchObject>(Get(fTxt, "Properties"));
        Assert.Equal(4, IntValue(Get(fTxt, "Size")));
        Ok(Put(fTxt, "Type", 10));
        Assert.Equal(10, IntValue(Get(fTxt, "Type")));
        Assert.Equal(0, IntValue(Get(fTxt, "Size")));
        // Pre-attach Field Properties Append still fails 3219 from DAO.Property (prop-errors-accdb call 180).
        DispatchObject fldUserProp = As<DispatchObject>(Method(fTxt, "CreateProperty", "ColProp", 10, "fld-val"));
        Failure detachedFldAppend = Fail(Method(preFldProps, "Append", fldUserProp));
        Assert.Equal(3219, detachedFldAppend.Number);
        Assert.Equal("DAO.Property", detachedFldAppend.Source);

        // (3) dbText(50) -> Type=dbLong (4) => Size=4; same-type dbText(50) -> dbText preserves Size=50; unrecorded type refused.
        NewFieldObject fNum = As<NewFieldObject>(Method(td, "CreateField", "Num", 10, 50));
        Assert.Equal(50, IntValue(Get(fNum, "Size")));
        Ok(Put(fNum, "Type", 10));
        Assert.Equal(50, IntValue(Get(fNum, "Size")));
        Ok(Put(fNum, "Type", 4));
        Assert.Equal(4, IntValue(Get(fNum, "Size")));
        Failure unrecType = Fail(Put(fNum, "Type", 7));
        Assert.Equal(FailureKind.NotModelled, unrecType.Kind);
        Assert.StartsWith("NotModelled.DraftFieldType:", unrecType.Description, StringComparison.Ordinal);

        DispatchObject tdFields = As<DispatchObject>(Get(td, "Fields"));
        Ok(Method(tdFields, "Append", fId));
        Ok(Method(tdFields, "Append", fTxt));
        Ok(Method(tdFields, "Append", fNum));

        DispatchObject tdfs = As<DispatchObject>(Get(db, "TableDefs"));
        Ok(Method(tdfs, "Append", td));

        // Persisted Title column has Size=255 (not stale 4 from pre-SetType dbLong).
        Assert.Equal(255, IntValue(Get(fTxt, "Size")));

        // Pre-attach Properties wrappers now forward cleanly to attached TableDef/Field Properties!
        Ok(Method(preTdProps, "Append", tdUserProp));
        Ok(Method(preFldProps, "Append", fldUserProp));
        Assert.Equal("td-val", TextValue(Get(Item(preTdProps, "TagProp"), "Value")));
        Assert.Equal("fld-val", TextValue(Get(Item(preFldProps, "ColProp"), "Value")));

        // Also test direct attached TableDef.Fields.Append on a field whose Properties and Property("Value") were retrieved before Append.
        NewFieldObject fExtra = As<NewFieldObject>(Method(td, "CreateField", "Extra", 10, 30));
        DispatchObject preExtraProps = As<DispatchObject>(Get(fExtra, "Properties"));
        DispatchObject preExtraValProp = Item(preExtraProps, "Value");
        DispatchObject extraProp = As<DispatchObject>(Method(fExtra, "CreateProperty", "ExtraTag", 10, "extra-val"));
        AssertDaoError(Method(preExtraProps, "Append", extraProp), 3219);
        Ok(Method(tdFields, "Append", fExtra));
        Ok(Method(preExtraProps, "Append", extraProp));
        Assert.Equal("extra-val", TextValue(Get(Item(preExtraProps, "ExtraTag"), "Value")));
        // Pre-attach Property("Value") on attached Field strips PublishesErrorInfo (matching DefinitionFieldObject).
        Failure extraValErr = Fail(Get(preExtraValProp, "Value"));
        Assert.Equal(3219, extraValErr.Number);
        Assert.False(extraValErr.PublishesErrorInfo);

        Ok(Method(db, "Close"));

        // Reopen database and confirm persisted Size=255 and user properties!
        DatabaseObject reopened = OpenDatabase(eng, path, readOnly: true);
        DispatchObject reopenedTd = Item(As<DispatchObject>(Get(reopened, "TableDefs")), "AttachedT");
        Assert.Equal("td-val", TextValue(Get(Item(As<DispatchObject>(Get(reopenedTd, "Properties")), "TagProp"), "Value")));
        DispatchObject reopenedFields = As<DispatchObject>(Get(reopenedTd, "Fields"));
        DispatchObject reopenedTitle = Item(reopenedFields, "Title");
        Assert.Equal(255, IntValue(Get(reopenedTitle, "Size")));
        Assert.Equal("fld-val", TextValue(Get(Item(As<DispatchObject>(Get(reopenedTitle, "Properties")), "ColProp"), "Value")));
        DispatchObject reopenedExtra = Item(reopenedFields, "Extra");
        Assert.Equal("extra-val", TextValue(Get(Item(As<DispatchObject>(Get(reopenedExtra, "Properties")), "ExtraTag"), "Value")));
        Ok(Method(reopened, "Close"));
    }

    // -------------------------------------------------------------------------
    // 4. BUG-CRB-096 — SelectFieldObject complex read on added row, GetRows with added rows, 0-byte CopyByteArray
    // -------------------------------------------------------------------------

    [Fact]
    public void Target4_SelectRecordset_AddedRowComplexFk_GetRowsWithAddedRows_AndZeroByteCopyByteArray()
    {
        string path = TempPath("w121-select-added.accdb");
        DBEngineObject eng = CreateEngine(0xDA0_1214);
        DatabaseObject db = CreateDatabase(eng, path);

        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, Name TEXT(20))", DbFailOnError));
        DispatchObject tdfs = As<DispatchObject>(Get(db, "TableDefs"));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject td = Item(tdfs, "T");
        Ok(Method(As<DispatchObject>(Get(td, "Fields")), "Append",
            As<DispatchObject>(Method(td, "CreateField", "Tags", 109, 20))));

        // 4A-1: Empty base table (Cursor.Eof == true) -> AddNew+Update -> MoveFirst (IsOnAddedRow) -> read complex field!
        SelectRecordsetObject emptyRs = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT * FROM T ORDER BY ID", DbOpenDynaset));
        Assert.True(BoolValue(Get(emptyRs, "EOF")));
        Ok(Method(emptyRs, "AddNew"));
        Ok(Put(FieldObj(emptyRs, "ID"), "Value", 1));
        Ok(Put(FieldObj(emptyRs, "Name"), "Value", "first"));
        DispatchObject cEmptyAdd = As<DispatchObject>(Get(FieldObj(emptyRs, "Tags"), "Value"));
        Ok(Method(cEmptyAdd, "AddNew"));
        Ok(Put(FieldObj(cEmptyAdd, "Value"), "Value", "a1"));
        Ok(Method(cEmptyAdd, "Update"));
        Ok(Method(cEmptyAdd, "AddNew"));
        Ok(Put(FieldObj(cEmptyAdd, "Value"), "Value", "a2"));
        Ok(Method(cEmptyAdd, "Update"));
        Ok(Method(emptyRs, "Update"));

        Ok(Method(emptyRs, "MoveFirst"));
        Assert.Equal(1, IntValue(Get(FieldObj(emptyRs, "ID"), "Value")));
        Assert.Equal(["a1", "a2"], ReadChildValues(emptyRs, "Tags"));

        // Empty-base GetRows walks surviving added rows and reaches EOF cleanly.
        Ok(Method(emptyRs, "AddNew"));
        Ok(Put(FieldObj(emptyRs, "ID"), "Value", 2));
        Ok(Put(FieldObj(emptyRs, "Name"), "Value", "second"));
        Ok(Method(emptyRs, "Update"));
        Ok(Method(emptyRs, "MoveFirst"));
        CallResult emptyAddedRows = Method(emptyRs, "GetRows", 10);
        try
        {
            Assert.True(emptyAddedRows.Failure is null, emptyAddedRows.Failure?.Description);
            nint psa = emptyAddedRows.Value!.Pointer->Pointer;
            (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
            Assert.Equal(2, shape.Length);
            Assert.Equal(3, shape[0].Count); // ID, Name, Tags
            Assert.Equal(2, shape[1].Count); // 2 added rows
            Assert.Equal(1, (int)((NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0))->Int64);
            Assert.Equal(2, (int)((NativeVariant*)SafeArrays.ElementPointer(psa, 0, 1))->Int64);
            Assert.True(BoolValue(Get(emptyRs, "EOF")));
            Assert.False(BoolValue(Get(emptyRs, "BOF")));
        }
        finally
        {
            emptyAddedRows.ReleaseUntaken();
            emptyAddedRows.Value?.Dispose();
        }
        Ok(Method(emptyRs, "Close"));

        // 4A-2: Non-empty base table -> AddNew+Update -> MoveLast (IsOnAddedRow while base Cursor sits on row 1) -> reads added row's own FK!
        SelectRecordsetObject nonEmptyRs = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT * FROM T ORDER BY ID", DbOpenDynaset));
        Assert.Equal(1, IntValue(Get(FieldObj(nonEmptyRs, "ID"), "Value")));
        Ok(Method(nonEmptyRs, "AddNew"));
        Ok(Put(FieldObj(nonEmptyRs, "ID"), "Value", 3));
        Ok(Put(FieldObj(nonEmptyRs, "Name"), "Value", "third"));
        DispatchObject cThird = As<DispatchObject>(Get(FieldObj(nonEmptyRs, "Tags"), "Value"));
        Ok(Method(cThird, "AddNew"));
        Ok(Put(FieldObj(cThird, "Value"), "Value", "third-only"));
        Ok(Method(cThird, "Update"));
        Ok(Method(nonEmptyRs, "Update"));

        Ok(Method(nonEmptyRs, "MoveLast"));
        Assert.Equal(3, IntValue(Get(FieldObj(nonEmptyRs, "ID"), "Value")));
        Assert.Equal(["third-only"], ReadChildValues(nonEmptyRs, "Tags"));
        Ok(Method(nonEmptyRs, "Close"));

        // 4B: GetRows walking surviving base rows (skipping a deleted base row) into surviving _addedRows, plus 1-by-1 stepping & MovePrevious.
        // Use a non-complex table G so base-row Delete is recorded (complex-table row delete is honestly refused by BUG-CRB-038).
        Ok(Method(db, "Execute", "CREATE TABLE G (ID LONG CONSTRAINT PK_G PRIMARY KEY, Name TEXT(20))", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO G (ID, Name) VALUES (1, 'first')", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO G (ID, Name) VALUES (2, 'second')", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO G (ID, Name) VALUES (3, 'third')", DbFailOnError));
        SelectRecordsetObject grRs = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT ID, Name FROM G ORDER BY ID", DbOpenDynaset));
        // Base rows: 1, 2, 3. Delete base row 2, add rows 4 and 5.
        Ok(Method(grRs, "MoveNext"));
        Assert.Equal(2, IntValue(Get(FieldObj(grRs, "ID"), "Value")));
        Ok(Method(grRs, "Delete"));
        Ok(Method(grRs, "AddNew"));
        Ok(Put(FieldObj(grRs, "ID"), "Value", 4));
        Ok(Put(FieldObj(grRs, "Name"), "Value", "fourth"));
        Ok(Method(grRs, "Update"));
        Ok(Method(grRs, "AddNew"));
        Ok(Put(FieldObj(grRs, "ID"), "Value", 5));
        Ok(Put(FieldObj(grRs, "Name"), "Value", "fifth"));
        Ok(Method(grRs, "Update"));

        Ok(Method(grRs, "MoveFirst"));
        CallResult allRows = Method(grRs, "GetRows", 10);
        try
        {
            Assert.True(allRows.Failure is null, allRows.Failure?.Description);
            nint psa = allRows.Value!.Pointer->Pointer;
            (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
            Assert.Equal(2, shape[0].Count);
            Assert.Equal(4, shape[1].Count); // 1, 3, 4, 5
            Assert.Equal(1, (int)((NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0))->Int64);
            Assert.Equal(3, (int)((NativeVariant*)SafeArrays.ElementPointer(psa, 0, 1))->Int64);
            Assert.Equal(4, (int)((NativeVariant*)SafeArrays.ElementPointer(psa, 0, 2))->Int64);
            Assert.Equal(5, (int)((NativeVariant*)SafeArrays.ElementPointer(psa, 0, 3))->Int64);
            Assert.True(BoolValue(Get(grRs, "EOF")));
            Assert.False(BoolValue(Get(grRs, "BOF")));
        }
        finally
        {
            allRows.ReleaseUntaken();
            allRows.Value?.Dispose();
        }
        // MovePrevious from added EOF lands cleanly on row 5.
        Ok(Method(grRs, "MovePrevious"));
        Assert.Equal(5, IntValue(Get(FieldObj(grRs, "ID"), "Value")));

        // Single-row GetRows(1) across base->added boundary.
        Ok(Method(grRs, "MoveFirst"));
        Ok(Method(grRs, "MoveNext")); // row 3 (last surviving base row)
        CallResult step1 = Method(grRs, "GetRows", 1);
        try
        {
            Assert.True(step1.Failure is null, step1.Failure?.Description);
            Assert.Equal(3, (int)((NativeVariant*)SafeArrays.ElementPointer(step1.Value!.Pointer->Pointer, 0, 0))->Int64);
            Assert.False(BoolValue(Get(grRs, "EOF")));
            Assert.Equal(4, IntValue(Get(FieldObj(grRs, "ID"), "Value")));
        }
        finally
        {
            step1.ReleaseUntaken();
            step1.Value?.Dispose();
        }
        Ok(Method(grRs, "Close"));
        Ok(Method(db, "Close"));

        // 4C: SqlResults.CopyByteArray admits a valid 0-byte 1-D VT_ARRAY|VT_UI1 (non-null SAFEARRAY pointer).
        nint zeroLenArray = SafeArrays.Create(VarType.UI1, (0, 0));
        using OwnedVariant zeroInput = OwnedVariant.TakeArray(zeroLenArray, VarType.UI1);
        CallResult copied = SqlResults.Of(*zeroInput.Pointer, "Field.Value");
        try
        {
            Assert.True(copied.Failure is null, copied.Failure?.Description);
            nint copiedPsa = copied.Value!.Pointer->Pointer;
            Assert.NotEqual(0, copiedPsa);
            (int Lower, int Count)[] shape = SafeArrays.Shape(copiedPsa);
            Assert.Single(shape);
            Assert.Equal(0, shape[0].Lower);
            Assert.Equal(0, shape[0].Count);
        }
        finally
        {
            copied.ReleaseUntaken();
            copied.Value?.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // 5. BUG-CRB-096 — RecordsetObject.Clone & Requery live PrivateOverlay extent
    // -------------------------------------------------------------------------

    [Fact]
    public void Target5_RecordsetCloneAndRequery_SeeUncommittedPrivateOverlayGrowth()
    {
        // BUG-CRB-096: TableCursor.Clone and PopulationCursor.Requery must pass live PrivateOverlay extent
        // (PageAllocator.ExtentOf) so rows on newly allocated uncommitted overlay pages remain visible.
        string path = TempPath("w121-overlay-extent.accdb");
        DBEngineObject eng = CreateEngine(0xDA0_1215);
        DatabaseObject db = CreateDatabase(eng, path);
        Ok(Method(db, "Execute", "CREATE TABLE BigT (ID LONG CONSTRAINT PK_BigT PRIMARY KEY, Pad TEXT(250))", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO BigT (ID, Pad) VALUES (1, 'seed')", DbFailOnError));

        DispatchObject ws = Item(As<DispatchObject>(Get(eng, "Workspaces")), 0);
        Ok(Method(ws, "BeginTrans"));

        RecordsetObject rsTable = As<RecordsetObject>(Method(db, "OpenRecordset", "BigT", DbOpenTable));
        RecordsetObject rsDyn = As<RecordsetObject>(Method(db, "OpenRecordset", "BigT", DbOpenDynaset));

        // Insert 45 wide rows (~22 KB > 5 new data pages) inside the transaction so PrivateOverlay grows past StoragePageCount.
        string payload = new('Z', 240);
        for (int id = 2; id <= 46; id++)
        {
            Ok(Method(db, "Execute", $"INSERT INTO BigT (ID, Pad) VALUES ({id}, '{payload}')", DbFailOnError));
        }

        // Table-type Clone must traverse newly allocated PrivateOverlay pages without extent failure!
        RecordsetObject cloned = As<RecordsetObject>(Method(rsTable, "Clone"));
        Ok(Method(cloned, "MoveLast"));
        Assert.Equal(46, IntValue(Get(FieldObj(cloned, "ID"), "Value")));
        Ok(Method(cloned, "Close"));

        // Dynaset Requery must also see all rows on newly allocated PrivateOverlay pages!
        Ok(Method(rsDyn, "Requery"));
        Ok(Method(rsDyn, "MoveLast"));
        Assert.Equal(46, IntValue(Get(FieldObj(rsDyn, "ID"), "Value")));

        Ok(Method(rsDyn, "Close"));
        Ok(Method(rsTable, "Close"));
        Ok(Method(ws, "Rollback"));

        // After Rollback, only seed row 1 survives.
        SelectRecordsetObject check = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT COUNT(*) AS C FROM BigT", DbOpenSnapshot));
        Assert.Equal(1, IntValue(Get(FieldObj(check, "C"), "Value")));
        Ok(Method(check, "Close"));
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // 6. BUG-CRB-072 item 2 — Linked OpenComplexFlatTable routing & dbOpenSnapshot linked overlay isolation
    // -------------------------------------------------------------------------

    [Fact]
    public void Target6_LinkedComplexFlatTableRouting_And_SnapshotLinkedOverlayIsolation()
    {
        // BUG-CRB-072 item 2:
        // (a) ComSqlDatabase.OpenComplexFlatTable must route linked complex flat tables to the backend session/target
        //     without colliding with identically-numbered front-end local flat table page IDs.
        // (b) SelectSourceDatabase for dbOpenSnapshot / dbOpenForwardOnly on linked tables must freeze the linked
        //     session's PrivateOverlay rather than exposing subsequent mutable workspace transaction writes.
        string backendPath = TempPath("w121-backend.accdb");
        string frontendPath = TempPath("w121-frontend.accdb");
        DBEngineObject eng = CreateEngine(0xDA0_1216);

        // Build backend.accdb with complex MV text table BT(ID, Name, Tags).
        {
            DatabaseObject be = CreateDatabase(eng, backendPath);
            Ok(Method(be, "Execute", "CREATE TABLE BT (ID LONG CONSTRAINT PK_BT PRIMARY KEY, Name TEXT(30))", DbFailOnError));
            DispatchObject beTdfs = As<DispatchObject>(Get(be, "TableDefs"));
            Ok(Method(beTdfs, "Refresh"));
            DispatchObject beTd = Item(beTdfs, "BT");
            Ok(Method(As<DispatchObject>(Get(beTd, "Fields")), "Append",
                As<DispatchObject>(Method(beTd, "CreateField", "Tags", 109, 20))));
            Ok(Method(be, "Execute", "INSERT INTO BT (ID, Name) VALUES (1, 'be-row-1')", DbFailOnError));

            SelectRecordsetObject beRs = As<SelectRecordsetObject>(Method(be, "OpenRecordset", "SELECT * FROM BT WHERE ID = 1", DbOpenDynaset));
            Ok(Method(beRs, "Edit"));
            DispatchObject beCh = As<DispatchObject>(Get(FieldObj(beRs, "Tags"), "Value"));
            Ok(Method(beCh, "AddNew"));
            Ok(Put(FieldObj(beCh, "Value"), "Value", "be-alpha"));
            Ok(Method(beCh, "Update"));
            Ok(Method(beCh, "AddNew"));
            Ok(Put(FieldObj(beCh, "Value"), "Value", "be-beta"));
            Ok(Method(beCh, "Update"));
            Ok(Method(beRs, "Update"));
            Ok(Method(beRs, "Close"));
            Ok(Method(be, "Close"));
        }

        // Build frontend.accdb with an IDENTICALLY structured local table LT (allocating the same flat table page ID!)
        // PLUS a linked table LinkedBT -> backend.accdb!BT.
        DatabaseObject fe = CreateDatabase(eng, frontendPath);
        Ok(Method(fe, "Execute", "CREATE TABLE LT (ID LONG CONSTRAINT PK_LT PRIMARY KEY, Name TEXT(30))", DbFailOnError));
        DispatchObject feTdfs = As<DispatchObject>(Get(fe, "TableDefs"));
        Ok(Method(feTdfs, "Refresh"));
        DispatchObject feTd = Item(feTdfs, "LT");
        Ok(Method(As<DispatchObject>(Get(feTd, "Fields")), "Append",
            As<DispatchObject>(Method(feTd, "CreateField", "Tags", 109, 20))));
        Ok(Method(fe, "Execute", "INSERT INTO LT (ID, Name) VALUES (1, 'fe-row-1')", DbFailOnError));
        {
            SelectRecordsetObject feLocal = As<SelectRecordsetObject>(Method(fe, "OpenRecordset", "SELECT * FROM LT WHERE ID = 1", DbOpenDynaset));
            Ok(Method(feLocal, "Edit"));
            DispatchObject feCh = As<DispatchObject>(Get(FieldObj(feLocal, "Tags"), "Value"));
            Ok(Method(feCh, "AddNew"));
            Ok(Put(FieldObj(feCh, "Value"), "Value", "fe-only"));
            Ok(Method(feCh, "Update"));
            Ok(Method(feLocal, "Update"));
            Ok(Method(feLocal, "Close"));
        }

        // Attach LinkedBT -> backend.accdb!BT.
        NewTableDefObject linkTd = As<NewTableDefObject>(Method(fe, "CreateTableDef", "LinkedBT"));
        Ok(Put(linkTd, "Connect", $";DATABASE={backendPath}"));
        Ok(Put(linkTd, "SourceTableName", "BT"));
        Ok(Method(feTdfs, "Append", linkTd));

        // 6A-1 & 6A-2: Simultaneous SQL complex expansion on LinkedBT and local LT (which share the exact same
        // flat-table page ID in their respective files) resolves BOTH flat tables with zero page-ID collision!
        SelectRecordsetObject linkedExp = As<SelectRecordsetObject>(Method(fe, "OpenRecordset", "SELECT Name, Tags.Value AS TagVal FROM LinkedBT ORDER BY Tags.Value", DbOpenSnapshot));
        SelectRecordsetObject localExp = As<SelectRecordsetObject>(Method(fe, "OpenRecordset", "SELECT Name, Tags.Value AS TagVal FROM LT ORDER BY Tags.Value", DbOpenSnapshot));
        var beTags = new List<string>();
        while (!BoolValue(Get(linkedExp, "EOF")))
        {
            Assert.Equal("be-row-1", TextValue(Get(FieldObj(linkedExp, "Name"), "Value")));
            beTags.Add(TextValue(Get(FieldObj(linkedExp, "TagVal"), "Value")));
            Ok(Method(linkedExp, "MoveNext"));
        }
        Assert.Equal(["be-alpha", "be-beta"], beTags);

        var feTags = new List<string>();
        while (!BoolValue(Get(localExp, "EOF")))
        {
            Assert.Equal("fe-row-1", TextValue(Get(FieldObj(localExp, "Name"), "Value")));
            feTags.Add(TextValue(Get(FieldObj(localExp, "TagVal"), "Value")));
            Ok(Method(localExp, "MoveNext"));
        }
        Assert.Equal(["fe-only"], feTags);
        Ok(Method(localExp, "Close"));
        Ok(Method(linkedExp, "Close"));

        // 6B-1: Depth-0 dbOpenSnapshot (ORDER BY ID), multi-table join, derived table, and UNION ALL snapshots
        // on LinkedBT stay isolated from subsequent uncommitted BeginTrans PrivateOverlay writes AND CommitTrans publishes!
        DispatchObject ws = Item(As<DispatchObject>(Get(eng, "Workspaces")), 0);
        SelectRecordsetObject d0Snap = As<SelectRecordsetObject>(Method(fe, "OpenRecordset", "SELECT ID, Name FROM LinkedBT ORDER BY ID", DbOpenSnapshot));
        SelectRecordsetObject joinSnap = As<SelectRecordsetObject>(Method(fe, "OpenRecordset", "SELECT LT.ID, LinkedBT.Name AS BName FROM LT INNER JOIN LinkedBT ON LT.ID = LinkedBT.ID ORDER BY LT.ID", DbOpenSnapshot));
        SelectRecordsetObject derivedSnap = As<SelectRecordsetObject>(Method(fe, "OpenRecordset", "SELECT ID, Name FROM (SELECT ID, Name FROM LinkedBT) AS X ORDER BY ID", DbOpenSnapshot));
        SelectRecordsetObject unionSnap = As<SelectRecordsetObject>(Method(fe, "OpenRecordset", "SELECT ID, Name FROM LinkedBT WHERE ID = 1 UNION ALL SELECT ID, Name FROM LinkedBT WHERE ID = 2", DbOpenSnapshot));

        Ok(Method(ws, "BeginTrans"));
        Ok(Method(fe, "Execute", "UPDATE LinkedBT SET Name = 'tx-uncommitted' WHERE ID = 1", DbFailOnError));
        Ok(Method(fe, "Execute", "INSERT INTO LinkedBT (ID, Name) VALUES (2, 'tx-row-2')", DbFailOnError));

        // Uncommitted linked PrivateOverlay mutations must NOT leak into ANY depth-0 snapshot!
        Assert.Equal("be-row-1", TextValue(Get(FieldObj(d0Snap, "Name"), "Value")));
        Ok(Method(d0Snap, "MoveNext"));
        Assert.True(BoolValue(Get(d0Snap, "EOF")));
        Assert.Equal("be-row-1", TextValue(Get(FieldObj(joinSnap, "BName"), "Value")));
        Ok(Method(joinSnap, "MoveNext"));
        Assert.True(BoolValue(Get(joinSnap, "EOF")));
        Assert.Equal("be-row-1", TextValue(Get(FieldObj(derivedSnap, "Name"), "Value")));
        Ok(Method(derivedSnap, "MoveNext"));
        Assert.True(BoolValue(Get(derivedSnap, "EOF")));
        Assert.Equal("be-row-1", TextValue(Get(FieldObj(unionSnap, "Name"), "Value")));
        Ok(Method(unionSnap, "MoveNext"));
        Assert.True(BoolValue(Get(unionSnap, "EOF")));

        // Live dynaset sees the uncommitted transaction overlay mutations ('tx-uncommitted' and row 2).
        SelectRecordsetObject txDyn = As<SelectRecordsetObject>(Method(fe, "OpenRecordset", "SELECT ID, Name FROM LinkedBT ORDER BY ID", DbOpenDynaset));
        Assert.Equal("tx-uncommitted", TextValue(Get(FieldObj(txDyn, "Name"), "Value")));
        Ok(Method(txDyn, "MoveNext"));
        Assert.Equal(2, IntValue(Get(FieldObj(txDyn, "ID"), "Value")));
        Assert.Equal("tx-row-2", TextValue(Get(FieldObj(txDyn, "Name"), "Value")));
        Ok(Method(txDyn, "Close"));

        Ok(Method(ws, "CommitTrans"));
        Ok(Method(joinSnap, "Close"));
        Ok(Method(derivedSnap, "Close"));
        Ok(Method(unionSnap, "Close"));

        // Even AFTER CommitTrans, d0Snap keeps its registered linked ReadView ('be-row-1', 1 row).
        Ok(Method(d0Snap, "MoveFirst"));
        Assert.Equal("be-row-1", TextValue(Get(FieldObj(d0Snap, "Name"), "Value")));
        Ok(Method(d0Snap, "MoveNext"));
        Assert.True(BoolValue(Get(d0Snap, "EOF")));
        Ok(Method(d0Snap, "Close"));

        // 6B-2: Inside BeginTrans over an existing linked PrivateOverlay:
        // - dbOpenSnapshot reads the open-time overlay while unchanged, and keeps the recorded
        //   NotModelled.Edit.SnapshotOverlayMutated refusal if the overlay is mutated after open
        //   (matching local tables in DaoSelectDynamicOverlayTests).
        // - dbOpenForwardOnly freezes the linked overlay and does NOT expose later mutations.
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(fe, "Execute", "UPDATE LinkedBT SET Name = 'tx-before-snap' WHERE ID = 1", DbFailOnError));

        SelectRecordsetObject txSnap = As<SelectRecordsetObject>(Method(fe, "OpenRecordset", "SELECT ID, Name FROM LinkedBT ORDER BY ID", DbOpenSnapshot));
        SelectRecordsetObject txFwd = As<SelectRecordsetObject>(Method(fe, "OpenRecordset", "SELECT ID, Name FROM LinkedBT ORDER BY ID", DbOpenForwardOnly));
        DispatchObject txSnapName = FieldObj(txSnap, "Name");
        Assert.Equal("tx-before-snap", TextValue(Get(txSnapName, "Value")));

        Ok(Method(fe, "Execute", "UPDATE LinkedBT SET Name = 'tx-after-snap' WHERE ID = 1", DbFailOnError));
        Ok(Method(fe, "Execute", "UPDATE LinkedBT SET Name = 'tx-after-snap-2' WHERE ID = 2", DbFailOnError));

        Failure snapMutated = Fail(Get(txSnapName, "Value"));
        Assert.Equal(FailureKind.NotModelled, snapMutated.Kind);
        Assert.StartsWith("NotModelled.Edit.SnapshotOverlayMutated:", snapMutated.Description, StringComparison.Ordinal);
        Ok(Method(txSnap, "Close"));

        Assert.Equal("tx-before-snap", TextValue(Get(FieldObj(txFwd, "Name"), "Value")));
        Ok(Method(txFwd, "MoveNext"));
        Assert.Equal("tx-row-2", TextValue(Get(FieldObj(txFwd, "Name"), "Value")));
        Ok(Method(txFwd, "MoveNext"));
        Assert.True(BoolValue(Get(txFwd, "EOF")));
        Ok(Method(txFwd, "Close"));

        Ok(Method(ws, "Rollback"));
        Ok(Method(fe, "Close"));
    }
}
