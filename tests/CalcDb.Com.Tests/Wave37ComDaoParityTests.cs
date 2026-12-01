using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 37 Slot 1 COM DAO parity tests wiring Wave 36 <c>r-q57</c> <c>SchemaWriter</c> APIs and validating against
/// retained oracle records:
/// - <c>r-cat-1b/index-rename</c>, <c>r-cat-1b/tabledef-attributes-put</c>, and
///   <c>r-q57-ready-gate/rename-index-and-tdef-attrs-accdb</c> (<c>_Index.Name</c> put, <c>_TableDef.Attributes</c> put,
///   deferred close visibility + reopen persistence + 3284),
/// - <c>r-fix-cursor-dao/coll-delete-field-unindexed</c> and
///   <c>r-q57-ready-gate/dao-fields-delete-unindexed-accdb</c> (<c>TableDef.Fields.Delete</c> + deferred catalog view +
///   3265/3280 + snapshot open),
/// - <c>r-q57-ready-gate/tdef-append-defaultvalue-accdb</c> (draft pre-Append <c>DefaultValue</c>, <c>Required</c>,
///   <c>AllowZeroLength</c>, <c>ValidationRule</c>, <c>ValidationText</c> + defaulted <c>INSERT</c>),
/// - <c>r-q57-ready-gate/tdef-append-excl-counter-accdb</c> (exclusive <c>CreateDatabase</c> + <c>Counter</c> <c>TableDefs.Append</c>),
/// - <c>r-q57-ready-gate/tdef-append-guid-autoincr-accdb</c> (shared <c>dbGUID+dbAutoIncrField</c> 3001 rollback).
/// </summary>
public sealed unsafe class Wave37ComDaoParityTests : IDisposable
{
    private const string Cat1AccdbEmpty = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string Cat1bIdxAccdb = "cc095f8e207636d049b8d5e8afcff06625121cad872eca665dd1dd4e4779e86a";
    private const string Dao1bRichAccdb = "3b512c8f10e3ab22e434d9d6e69435bf231a310044b20cdb1c03069c1be34e95";

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA03_7000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<nint> _cells = [];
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
    public void Index_Name_put_and_TableDef_Attributes_put_match_r_cat_1b_and_r_q57()
    {
        // 1. r-cat-1b/index-rename calls 18..34: rename ixU -> ixU2, refresh re-sorts, duplicate ixDesc -> ixMulti fails 3284.
        string pathCat1b = CopyFixture(Cat1bIdxAccdb, ".accdb");
        DatabaseObject db1 = OpenDaoPath(pathCat1b, readOnly: false);
        DispatchObject tds1 = Recover<DispatchObject>(Ok(Get(db1, "TableDefs")));
        TableDefObject ti1 = Recover<TableDefObject>(Ok(Get(tds1, "Item", "TI")));
        DefinitionCollection ixs1 = Recover<DefinitionCollection>(Ok(Get(ti1, "Indexes")));
        DispatchObject iu1 = Item(ixs1, "ixU");
        Ok(Put(iu1, "Name", "ixU2"));
        Assert.Equal("ixU2", TextValue(Ok(Get(iu1, "Name"))));
        Ok(Method(ixs1, "Refresh"));
        Assert.Equal("ixU2", TextValue(Ok(Get(Item(ixs1, 5), "Name"))));
        DispatchObject id1 = Item(ixs1, "ixDesc");
        AssertDaoError(Put(id1, "Name", "ixMulti"), 3284, "DAO.Index", errorInfo: false, "Index already exists.");
        Assert.Equal("ixDesc", TextValue(Ok(Get(id1, "Name"))));
        Ok(Method(db1, "Close"));

        // 2. r-q57-ready-gate/rename-index-and-tdef-attrs-accdb calls 6..38: sequential rename on held wrapper + TableDef.Attributes.
        string pathQ57 = CopyFixture(Cat1bIdxAccdb, ".accdb");
        DatabaseObject db2 = OpenDaoPath(pathQ57, readOnly: false);
        DispatchObject tds2 = Recover<DispatchObject>(Ok(Get(db2, "TableDefs")));
        TableDefObject ti2 = Recover<TableDefObject>(Ok(Get(tds2, "Item", "TI")));
        DefinitionCollection ixs2 = Recover<DefinitionCollection>(Ok(Get(ti2, "Indexes")));
        DispatchObject iu2 = Item(ixs2, "ixU");
        Ok(Put(iu2, "Name", "ixU2_longer"));
        Assert.Equal("ixU2_longer", TextValue(Ok(Get(iu2, "Name"))));
        Ok(Put(iu2, "Name", "ix"));
        Assert.Equal("ix", TextValue(Ok(Get(iu2, "Name"))));

        TableDefObject tdfTi = Recover<TableDefObject>(Ok(Get(tds2, "Item", "TI")));
        Ok(Put(tdfTi, "Attributes", 1));
        Assert.Equal(1, Int32Value(Ok(Get(tdfTi, "Attributes"))));
        Ok(Method(tds2, "Refresh"));
        Assert.Equal(1, Int32Value(Ok(Get(Item(tds2, "TI"), "Attributes"))));

        TableDefObject tdfTj = Recover<TableDefObject>(Ok(Get(tds2, "Item", "TJ")));
        Ok(Put(tdfTj, "Attributes", unchecked((int)0x80000000)));
        Assert.Equal(unchecked((int)0x80000000), Int32Value(Ok(Get(tdfTj, "Attributes"))));
        Ok(Method(tds2, "Refresh"));
        Assert.Equal(unchecked((int)0x80000002), Int32Value(Ok(Get(Item(tds2, "TJ"), "Attributes"))));
        Ok(Method(db2, "Close"));

        DatabaseObject reopened = OpenDaoPath(pathQ57, readOnly: true);
        DispatchObject tdsR = Recover<DispatchObject>(Ok(Get(reopened, "TableDefs")));
        TableDefObject tiR = Recover<TableDefObject>(Ok(Get(tdsR, "Item", "TI")));
        Assert.Equal(1, Int32Value(Ok(Get(tiR, "Attributes"))));
        Assert.Equal(unchecked((int)0x80000002), Int32Value(Ok(Get(Item(tdsR, "TJ"), "Attributes"))));
        DispatchObject ixsR = Recover<DispatchObject>(Ok(Get(tiR, "Indexes")));
        Assert.Equal("ix", TextValue(Ok(Get(Item(ixsR, "ix"), "Name"))));
        Ok(Method(reopened, "Close"));
    }

    [Fact]
    public void TableDef_Fields_Delete_unindexed_and_flush_match_r_fix_cursor_dao_and_r_q57()
    {
        // 1. r-fix-cursor-dao/coll-delete-field-unindexed calls 91..119: errors + delete TText + deferred Refresh + OpenRecordset(4).
        string pathSingle = CopyFixture(Dao1bRichAccdb, ".accdb");
        DatabaseObject db1 = OpenDaoPath(pathSingle, readOnly: false);
        TableDefObject td1 = Recover<TableDefObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(db1, "TableDefs"))), "Item", "Typed")));
        DispatchObject tf1 = Recover<DispatchObject>(Ok(Get(td1, "Fields")));
        AssertDaoError(Method(tf1, "Delete", "NoSuch"), 3265, "DAO.Fields", errorInfo: false, "Item not found in this collection.");
        AssertDaoError(Method(tf1, "Delete", "K"), 3280, "DAO.Fields", errorInfo: false, "Cannot delete a field that is part of an index or is needed by the system.");
        Ok(Method(tf1, "Delete", "TText"));
        Assert.Equal(13, Int16Value(Ok(Get(tf1, "Count"))));
        AssertDaoError(Get(tf1, "Item", "TText"), 3265, "DAO.Fields", errorInfo: false, "Item not found in this collection.");
        Ok(Method(tf1, "Refresh"));
        Assert.Equal(13, Int16Value(Ok(Get(tf1, "Count"))));

        RecordsetObject rs1 = Recover<RecordsetObject>(Ok(Method(db1, "OpenRecordset", "Typed", 4)));
        DispatchObject rf1 = Recover<DispatchObject>(Ok(Get(rs1, "Fields")));
        Assert.Equal(13, Int16Value(Ok(Get(rf1, "Count"))));
        Assert.Equal(1, Int32Value(Ok(FieldValue(rs1, "K"))));
        Ok(Method(rs1, "Close"));
        Ok(Method(db1, "Close"));

        // 2. r-q57-ready-gate/dao-fields-delete-unindexed-accdb: sequential delete TText + TOle + indexed K refusal -> Close -> reopen 12 fields.
        string pathTwo = CopyFixture(Dao1bRichAccdb, ".accdb");
        DatabaseObject db2 = OpenDaoPath(pathTwo, readOnly: false);
        TableDefObject td2 = Recover<TableDefObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(db2, "TableDefs"))), "Item", "Typed")));
        DispatchObject tf2 = Recover<DispatchObject>(Ok(Get(td2, "Fields")));
        Ok(Method(tf2, "Delete", "TText"));
        Ok(Method(tf2, "Delete", "TOle"));
        AssertDaoError(Method(tf2, "Delete", "K"), 3280, "DAO.Fields", errorInfo: false, "Cannot delete a field that is part of an index or is needed by the system.");
        Ok(Method(db2, "Close"));

        DatabaseObject reopened = OpenDaoPath(pathTwo, readOnly: true);
        DispatchObject tdR = Item(Recover<DispatchObject>(Ok(Get(reopened, "TableDefs"))), "Typed");
        DispatchObject tfR = Recover<DispatchObject>(Ok(Get(tdR, "Fields")));
        Assert.Equal(12, Int16Value(Ok(Get(tfR, "Count"))));
        SelectRecordsetObject rsSql = Recover<SelectRecordsetObject>(Ok(Method(reopened, "OpenRecordset", "SELECT K, TMemo, TByte FROM Typed", 4)));
        Assert.Equal(1, Int32Value(Ok(FieldValue(rsSql, "K"))));
        Assert.Equal("m", TextValue(Ok(FieldValue(rsSql, "TMemo"))));
        Assert.Equal(7, ByteValue(Ok(FieldValue(rsSql, "TByte"))));
        Ok(Method(rsSql, "Close"));
        Ok(Method(reopened, "Close"));
    }

    [Fact]
    public void Draft_TableDefs_Append_with_pre_Append_properties_matches_r_q57()
    {
        // r-q57-ready-gate/tdef-append-defaultvalue-accdb calls 7..42.
        string path = CopyFixture(Cat1AccdbEmpty, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);
        DispatchObject tp = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "TP")));
        DispatchObject tpf = Recover<DispatchObject>(Ok(Get(tp, "Fields")));

        DispatchObject f1 = Recover<DispatchObject>(Ok(Method(tp, "CreateField", "ID", 4)));
        Ok(Put(f1, "Attributes", 16));
        Ok(Method(tpf, "Append", f1));

        DispatchObject f2 = Recover<DispatchObject>(Ok(Method(tp, "CreateField", "TxtDef", 10, 20)));
        Ok(Put(f2, "DefaultValue", "\"abc\""));
        Ok(Method(tpf, "Append", f2));

        DispatchObject f3 = Recover<DispatchObject>(Ok(Method(tp, "CreateField", "NumDef", 4)));
        Ok(Put(f3, "DefaultValue", "5"));
        Ok(Method(tpf, "Append", f3));

        DispatchObject f4 = Recover<DispatchObject>(Ok(Method(tp, "CreateField", "Req", 10, 10)));
        Ok(Put(f4, "Required", true));
        Ok(Put(f4, "AllowZeroLength", true));
        Ok(Method(tpf, "Append", f4));

        DispatchObject f5 = Recover<DispatchObject>(Ok(Method(tp, "CreateField", "Qty", 4)));
        Ok(Put(f5, "ValidationRule", "> 0"));
        Ok(Put(f5, "ValidationText", "Qty must be positive"));
        Ok(Method(tpf, "Append", f5));

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tds, "Append", tp));
        Ok(Method(db, "Execute", "INSERT INTO TP (Req, Qty) VALUES ('ok', 7)", 128));
        Ok(Method(db, "Close"));

        DatabaseObject reopened = OpenDaoPath(path, readOnly: true);
        DispatchObject tdR = Item(Recover<DispatchObject>(Ok(Get(reopened, "TableDefs"))), "TP");
        Assert.Equal("\"abc\"", TextValue(Ok(Get(FieldObj(tdR, "TxtDef"), "DefaultValue"))));
        Assert.Equal("5", TextValue(Ok(Get(FieldObj(tdR, "NumDef"), "DefaultValue"))));
        Assert.True(BoolValue(Ok(Get(FieldObj(tdR, "Req"), "Required"))));
        Assert.True(BoolValue(Ok(Get(FieldObj(tdR, "Req"), "AllowZeroLength"))));
        Assert.Equal("> 0", TextValue(Ok(Get(FieldObj(tdR, "Qty"), "ValidationRule"))));
        Assert.Equal("Qty must be positive", TextValue(Ok(Get(FieldObj(tdR, "Qty"), "ValidationText"))));

        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(reopened, "OpenRecordset", "SELECT ID, TxtDef, NumDef, Req, Qty FROM TP", 4)));
        Assert.Equal(1, Int32Value(Ok(FieldValue(rs, "ID"))));
        Assert.Equal("abc", TextValue(Ok(FieldValue(rs, "TxtDef"))));
        Assert.Equal(5, Int32Value(Ok(FieldValue(rs, "NumDef"))));
        Assert.Equal("ok", TextValue(Ok(FieldValue(rs, "Req"))));
        Assert.Equal(7, Int32Value(Ok(FieldValue(rs, "Qty"))));
        Ok(Method(rs, "Close"));
        Ok(Method(reopened, "Close"));
    }

    [Fact]
    public void Exclusive_CreateDatabase_Counter_TableDefs_Append_matches_r_q57()
    {
        // r-q57-ready-gate/tdef-append-excl-counter-accdb calls 3..41 (CreateDatabase dbVersion120 + exclusive OpenDatabase).
        string path = TempPath(".accdb");
        DBEngineObject eng = OpenEngine();
        DatabaseObject db1 = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        _databases.Add(db1);

        DispatchObject r3 = Recover<DispatchObject>(Ok(Method(db1, "CreateTableDef", "R3")));
        DispatchObject fl1 = Recover<DispatchObject>(Ok(Get(r3, "Fields")));
        DispatchObject fId1 = Recover<DispatchObject>(Ok(Method(r3, "CreateField", "ID", 4)));
        Ok(Put(fId1, "Attributes", 16));
        Ok(Method(fl1, "Append", fId1));
        DispatchObject fS1 = Recover<DispatchObject>(Ok(Method(r3, "CreateField", "S", 10, 10)));
        Ok(Method(fl1, "Append", fS1));

        DispatchObject tds1 = Recover<DispatchObject>(Ok(Get(db1, "TableDefs")));
        Ok(Method(tds1, "Append", r3));
        Ok(Method(db1, "Execute", "INSERT INTO R3 (S) VALUES ('r1')", 128));
        Ok(Method(db1, "Close"));

        Ok(DatabaseObject.Open(eng.Engine.DefaultWorkspace, path, exclusive: true, readOnly: false, out DatabaseObject? db2));
        Assert.NotNull(db2);
        _databases.Add(db2!);
        DispatchObject r4 = Recover<DispatchObject>(Ok(Method(db2!, "CreateTableDef", "R4")));
        DispatchObject fl2 = Recover<DispatchObject>(Ok(Get(r4, "Fields")));
        DispatchObject fId2 = Recover<DispatchObject>(Ok(Method(r4, "CreateField", "ID", 4)));
        Ok(Put(fId2, "Attributes", 16));
        Ok(Method(fl2, "Append", fId2));
        DispatchObject fS2 = Recover<DispatchObject>(Ok(Method(r4, "CreateField", "S", 10, 10)));
        Ok(Method(fl2, "Append", fS2));
        DispatchObject tds2 = Recover<DispatchObject>(Ok(Get(db2!, "TableDefs")));
        Ok(Method(tds2, "Append", r4));
        Ok(Method(db2!, "Close"));

        DatabaseObject reopened = OpenDaoPath(path, readOnly: false);
        Ok(Method(reopened, "Execute", "INSERT INTO R4 (S) VALUES ('a')", 128));
        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(reopened, "OpenRecordset", "SELECT ID, S FROM R4", 4)));
        Assert.Equal(1, Int32Value(Ok(FieldValue(rs, "ID"))));
        Assert.Equal("a", TextValue(Ok(FieldValue(rs, "S"))));
        Ok(Method(rs, "Close"));
        Ok(Method(reopened, "Close"));
    }

    [Fact]
    public void Shared_dbGUID_dbAutoIncrField_3001_rollback_matches_r_q57()
    {
        // r-q57-ready-gate/tdef-append-guid-autoincr-accdb calls 7..40.
        string path = CopyFixture(Cat1AccdbEmpty, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);

        DispatchObject tFail = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "AG")));
        DispatchObject flFail = Recover<DispatchObject>(Ok(Get(tFail, "Fields")));
        DispatchObject fi = Recover<DispatchObject>(Ok(Method(tFail, "CreateField", "ID", 4)));
        Ok(Method(flFail, "Append", fi));
        DispatchObject fg = Recover<DispatchObject>(Ok(Method(tFail, "CreateField", "G", 15)));
        Ok(Put(fg, "Attributes", 16));
        Ok(Method(flFail, "Append", fg));

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        AssertDaoError(Method(tds, "Append", tFail), 3001, "DAO.TableDef", errorInfo: false, "Invalid argument.");
        AssertDaoError(Get(tds, "Item", "AG"), 3265, "DAO.TableDefs", errorInfo: false, "Item not found in this collection.");

        DispatchObject tPlain = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "AGPlain")));
        DispatchObject flPlain = Recover<DispatchObject>(Ok(Get(tPlain, "Fields")));
        DispatchObject fi2 = Recover<DispatchObject>(Ok(Method(tPlain, "CreateField", "ID", 4)));
        Ok(Method(flPlain, "Append", fi2));
        DispatchObject fg2 = Recover<DispatchObject>(Ok(Method(tPlain, "CreateField", "G", 15)));
        Ok(Method(flPlain, "Append", fg2));
        Ok(Method(tds, "Append", tPlain));
        Ok(Method(db, "Close"));

        DatabaseObject reopened = OpenDaoPath(path, readOnly: true);
        DispatchObject tdsR = Recover<DispatchObject>(Ok(Get(reopened, "TableDefs")));
        AssertDaoError(Get(tdsR, "Item", "AG"), 3265, "DAO.TableDefs", errorInfo: false, "Item not found in this collection.");
        Assert.Equal("AGPlain", TextValue(Ok(Get(Item(tdsR, "AGPlain"), "Name"))));
        Ok(Method(reopened, "Close"));
    }

    private DBEngineObject OpenEngine()
    {
        if (_eng is null)
        {
            nint ptr;
            Assert.Equal(HResults.S_OK, DBEngineObject.Create(_daoBinding, 0, ComIids.IDispatch, &ptr));
            _held.Add(ptr);
            _eng = ComObject.Recover<DBEngineObject>(ptr);
        }
        return _eng;
    }

    private DatabaseObject OpenDaoPath(string path, bool readOnly)
    {
        Ok(DatabaseObject.Open(OpenEngine().Engine.DefaultWorkspace, path, exclusive: false, readOnly: readOnly, out DatabaseObject? db));
        Assert.NotNull(db);
        _databases.Add(db!);
        return db!;
    }

    private string CopyFixture(string sha256, string extension)
    {
        string path = TempPath(extension);
        File.WriteAllBytes(path, ArtifactStore.ForRepository(RepoRoot()).ReadAll(sha256));
        return path;
    }

    private string TempPath(string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w37-{Guid.NewGuid():N}{extension}");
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

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add(result.Scalar.Pointer);
        return obj;
    }

    private static byte ByteValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.UI1, (VarType)v.Vt);
        byte val = unchecked((byte)v.Int64);
        result.ReleaseUntaken();
        return val;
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
