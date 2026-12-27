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
/// Wave 27 Slot 1 behavioral parity tests covering:
/// 1) Pending QueryDef release/lifecycle safety across CreateQueryDef -> Release -> db.QueryDefs,
/// 2) Held TableDef rebinding on SQL DROP TABLE + CREATE TABLE of the same name (r-q-cursor-dao/id-recreate-same-name-held),
/// 3) Saved UNION QueryDef OpenRecordset(dbOpenDynaset) returning Updatable=False (r-cat-1b/qd-updatable-by-shape #46..#51),
/// 4) TableDef.RecordCount session caching until TableDefs.Refresh (r-q19-growth-open),
/// 5) LongText lone-surrogate / odd-byte BSTR parameters failing QueryDef.Execute 3061 (r-fix-wire-ado/create-param #1078..#1132).
/// </summary>
public sealed unsafe class Wave27ComQdPctBehTests : IDisposable
{
    private const string Cat1bBaseAccdb = "c875186a30d15756bfd03332da860ad60a9f6e14c470d0cf585e5617d8ae08a3";
    private const string QCursorDaoMain = "37cb1596da09f7b6ba43f90571a8d381a057852eb7d762c73044c0a839134012";
    private const string Fmt2bWAccdb = "4f42d3faa7c46ac394eaa6c8a62df0cbec4bbf1af93e84ea7f794fb2b98303be";
    private const string WireBlankAccdb = "6ac3ae9f64871e1a452e80f3164207d81c15619222251c524c527783c76090ef";

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA02_7000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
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
            try
            {
                File.Delete(path);
                File.Delete(Path.ChangeExtension(path, ".laccdb"));
            }
            catch
            {
            }
        }
    }

    [Fact]
    public void Pending_created_querydefs_released_before_collection_fetch_do_not_double_release_or_corrupt_database()
    {
        // Reproduces the Wave 26 QueryDef CandidateIncomplete crash shape across
        // r-cat-1b/{create-qd,qd-create-invalid-sql}, r-cat-1/create-accdb-queries, r-fix-wire-ado/create-ado5,
        // r-q-fmt-sort/{query-props-accdb,rename-variants-accdb}, r-q2-cat-txn-lock/cat-v-requery-after-parameter-change:
        // CreateQueryDef before db.QueryDefs is fetched, then release the QueryDef wrapper BEFORE touching db.QueryDefs
        // (without forcing GC, so WeakReference still resolves to the OnFinalRelease-discarded QueryDefObject).
        DatabaseObject db = OpenDao(Cat1bBaseAccdb);

        nint releasedQdPtr = RecoverRaw(Ok(Method(db, "CreateQueryDef", "QReleasedBad", "SELECT ID FROM NoSuchTable;")));
        Marshal.Release(releasedQdPtr);

        nint releasedActionPtr = RecoverRaw(Ok(Method(db, "CreateQueryDef", "QReleasedAction", "UPDATE T SET A = 'x';")));
        Marshal.Release(releasedActionPtr);

        // Held across EnsureQueryDefsCollection -> must preserve COM identity.
        QueryDefObject qHeld = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "QHeld", "SELECT ID FROM T;")));

        DefinitionCollection qdfs = Recover<DefinitionCollection>(Ok(Get(db, "QueryDefs")));
        Assert.Same(qHeld, Recover<QueryDefObject>(Ok(Get(qdfs, "Item", "QHeld"))));

        QueryDefObject freshBad = Recover<QueryDefObject>(Ok(Get(qdfs, "Item", "QReleasedBad")));
        Assert.Equal("QReleasedBad", TextValue(Ok(Get(freshBad, "Name"))));
        AssertDaoError(Method(freshBad, "OpenRecordset", 4), 3078, "DAO.Database", errorInfo: false);

        // evidence/r-q-fmt-sort/query-props-accdb (06338a8d15.a1 calls 51..53, 63, 65[4].0..1):
        // after the created UPDATE QueryDef wrapper is released, a fresh wrapper materialized from db.QueryDefs
        // in the same session reports Type = 48 (dbQUpdate).
        QueryDefObject freshAction = Recover<QueryDefObject>(Ok(Get(qdfs, "Item", "QReleasedAction")));
        Assert.Equal(48, Int16Value(Ok(Get(freshAction, "Type"))));
        Assert.Contains("UPDATE", TextValue(Ok(Get(freshAction, "SQL"))), StringComparison.OrdinalIgnoreCase);

        Ok(Method(db, "Close"));
    }

    [Fact]
    public void Held_tabledef_rebinds_after_sql_drop_and_recreate_same_name_matching_r_q_cursor_dao()
    {
        // Replays r-q-cursor-dao/id-recreate-same-name-held (#8..#87).
        DatabaseObject db = OpenDao(QCursorDaoMain);
        Ok(Method(db, "Execute", "CREATE TABLE Rc1 (A LONG)"));
        Ok(Method(db, "Execute", "CREATE TABLE Rc2 (A LONG)"));

        DefinitionCollection tds = Recover<DefinitionCollection>(Ok(Get(db, "TableDefs")));
        Ok(Method(tds, "Refresh"));
        TableDefObject t1 = Recover<TableDefObject>(Ok(Get(tds, "Item", "Rc1")));
        TableDefObject t2 = Recover<TableDefObject>(Ok(Get(tds, "Item", "Rc2")));

        Ok(Method(tds, "Delete", "Rc1"));
        Ok(Method(db, "Execute", "CREATE TABLE Rc1 (B TEXT(5), C LONG)"));
        Ok(Method(db, "Execute", "DROP TABLE Rc2"));
        Ok(Method(db, "Execute", "CREATE TABLE Rc2 (B TEXT(5), C LONG)"));

        // t1 was invalidated by TableDefs.Delete("Rc1") -> 3420 (#18, #22).
        AssertDaoError(Get(t1, "Name"), 3420, "DAO.TableDef", errorInfo: false, DaoErrors.ObjectInvalid);
        AssertDaoError(Get(t1, "Fields"), 3420, "DAO.TableDef", errorInfo: false, DaoErrors.ObjectInvalid);

        // t2 was dropped+recreated via SQL -> Name="Rc2", Fields.Count=2 (#28, #33).
        Assert.Equal("Rc2", TextValue(Ok(Get(t2, "Name"))));
        DispatchObject hft2Before = Recover<DispatchObject>(Ok(Get(t2, "Fields")));
        Assert.Equal(2, Int16Value(Ok(Get(hft2Before, "Count"))));
        Assert.Equal("B", TextValue(Ok(Get(Item(hft2Before, 0), "Name"))));
        Assert.Equal("C", TextValue(Ok(Get(Item(hft2Before, 1), "Name"))));

        // After Refresh: t1 still invalid; t2 keeps identity and shows 2 fields; Item("Rc2") is same wrapper t2 (#38..#77).
        Ok(Method(tds, "Refresh"));
        AssertDaoError(Get(t1, "Name"), 3420, "DAO.TableDef", errorInfo: false, DaoErrors.ObjectInvalid);
        Assert.Equal("Rc2", TextValue(Ok(Get(t2, "Name"))));
        DispatchObject hft2After = Recover<DispatchObject>(Ok(Get(t2, "Fields")));
        Assert.Equal(2, Int16Value(Ok(Get(hft2After, "Count"))));
        TableDefObject n2 = Recover<TableDefObject>(Ok(Get(tds, "Item", "Rc2")));
        Assert.Same(t2, n2);
        Assert.Equal(2, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(n2, "Fields"))), "Count"))));
    }

    [Fact]
    public void Saved_union_querydef_opens_dynaset_with_updatable_false_matching_r_cat_1b()
    {
        // Replays r-cat-1b/qd-updatable-by-shape #44..#51 (QU5).
        DatabaseObject db = OpenDao(Cat1bBaseAccdb);
        QueryDefObject u4 = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "QU5", "SELECT ID, A FROM T UNION SELECT ID, A FROM W;")));
        Assert.True(BoolValue(Ok(Get(u4, "Updatable"))));

        SelectRecordsetObject ur4 = Recover<SelectRecordsetObject>(Ok(Method(u4, "OpenRecordset", 2)));
        Assert.Empty(_eng!.Engine.Errors);
        Assert.False(BoolValue(Ok(Get(ur4, "Updatable"))));
        Ok(Method(ur4, "Close"));
    }

    [Fact]
    public void Tabledef_recordcount_caches_first_session_read_until_tabledefs_refresh_matching_r_q19_growth_open()
    {
        // 1. r-q19-growth-open/rs-dynaset-delete-au1-td-before (#4..#22): read RecordCount before 3 dynaset Deletes -> stays 10.
        DatabaseObject dbDyn = OpenDao(Fmt2bWAccdb);
        {
            DefinitionCollection tds = Recover<DefinitionCollection>(Ok(Get(dbDyn, "TableDefs")));
            TableDefObject td = Recover<TableDefObject>(Ok(Get(tds, "Item", "Au1")));
            Assert.Equal(10, Int32Value(Ok(Get(td, "RecordCount"))));
        }
        SelectRecordsetObject rsDyn = Recover<SelectRecordsetObject>(Ok(Method(dbDyn, "OpenRecordset", "SELECT * FROM Au1 ORDER BY ID", 2)));
        for (int i = 0; i < 3; i++)
        {
            Ok(Method(rsDyn, "Delete"));
            Ok(Method(rsDyn, "MoveNext"));
        }
        {
            DefinitionCollection tds = Recover<DefinitionCollection>(Ok(Get(dbDyn, "TableDefs")));
            TableDefObject td = Recover<TableDefObject>(Ok(Get(tds, "Item", "Au1")));
            Assert.Equal(10, Int32Value(Ok(Get(td, "RecordCount"))));
        }
        Ok(Method(rsDyn, "Close"));
        {
            DefinitionCollection tds = Recover<DefinitionCollection>(Ok(Get(dbDyn, "TableDefs")));
            TableDefObject td = Recover<TableDefObject>(Ok(Get(tds, "Item", "Au1")));
            Assert.Equal(10, Int32Value(Ok(Get(td, "RecordCount"))));
            Ok(Method(tds, "Refresh"));
            Assert.Equal(7, Int32Value(Ok(Get(Recover<TableDefObject>(Ok(Get(tds, "Item", "Au1"))), "RecordCount"))));
        }

        // 2. r-q19-growth-open/rs-table-delete-au1 + td-refresh: table-type deletes update rs.RecordCount (9,8,7),
        // while TableDef.RecordCount keeps 10 until TableDefs.Refresh() reloads live count (9,8,7).
        DatabaseObject dbTbl = OpenDao(Fmt2bWAccdb);
        RecordsetObject rsTbl = Recover<RecordsetObject>(Ok(Method(dbTbl, "OpenRecordset", "Au1", 1)));
        Assert.Equal(10, Int32Value(Ok(Get(rsTbl, "RecordCount"))));
        DefinitionCollection tdsTbl = Recover<DefinitionCollection>(Ok(Get(dbTbl, "TableDefs")));
        Assert.Equal(10, Int32Value(Ok(Get(Recover<TableDefObject>(Ok(Get(tdsTbl, "Item", "Au1"))), "RecordCount"))));
        for (int expected = 9; expected >= 7; expected--)
        {
            Ok(Method(rsTbl, "Delete"));
            Ok(Method(rsTbl, "MoveNext"));
            Assert.Equal(expected, Int32Value(Ok(Get(rsTbl, "RecordCount"))));
            Assert.Equal(10, Int32Value(Ok(Get(Recover<TableDefObject>(Ok(Get(tdsTbl, "Item", "Au1"))), "RecordCount"))));
        }
        Ok(Method(rsTbl, "Close"));
        Assert.Equal(10, Int32Value(Ok(Get(Recover<TableDefObject>(Ok(Get(tdsTbl, "Item", "Au1"))), "RecordCount"))));
        Ok(Method(tdsTbl, "Refresh"));
        Assert.Equal(7, Int32Value(Ok(Get(Recover<TableDefObject>(Ok(Get(tdsTbl, "Item", "Au1"))), "RecordCount"))));

        // 3. r-q19-growth-open/rs-table-delete-au1-td-after: first TableDef.RecordCount read AFTER deletes sees 7.
        DatabaseObject dbAfter = OpenDao(Fmt2bWAccdb);
        RecordsetObject rsAfter = Recover<RecordsetObject>(Ok(Method(dbAfter, "OpenRecordset", "Au1", 1)));
        for (int i = 0; i < 3; i++)
        {
            Ok(Method(rsAfter, "Delete"));
            Ok(Method(rsAfter, "MoveNext"));
        }
        Assert.Equal(7, Int32Value(Ok(Get(Recover<TableDefObject>(Ok(Get(Recover<DefinitionCollection>(Ok(Get(dbAfter, "TableDefs"))), "Item", "Au1"))), "RecordCount"))));
        Ok(Method(rsAfter, "Close"));
    }

    [Fact]
    public void LongText_unusable_bstr_parameter_fails_querydef_execute_3061_matching_r_fix_wire_ado_create_param()
    {
        // Replays r-fix-wire-ado/create-param #1034..#1140.
        DatabaseObject db = OpenDao(WireBlankAccdb);
        Ok(Method(db, "Execute", "CREATE TABLE W27 (ID LONG, FMemo LONGTEXT)"));
        const string sql = "PARAMETERS pI Long, pV LongText; INSERT INTO W27 (ID, FMemo) VALUES (pI, pV);";

        // #1040 ("" -> Null), #1058 ("a\0b") succeed with RecordsAffected=1.
        {
            QueryDefObject qNull = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", sql)));
            DispatchObject ps = Recover<DispatchObject>(Ok(Get(qNull, "Parameters")));
            Ok(Put(Item(ps, "pI"), "Value", 900));
            Ok(Put(Item(ps, "pV"), "Value", ""));
            Assert.Equal(VarType.Null, ResultVarType(Ok(Get(Item(ps, "pV"), "Value"))));
            Ok(Method(qNull, "Execute", 128));
            Assert.Equal(1, Int32Value(Ok(Get(qNull, "RecordsAffected"))));
            Ok(Method(qNull, "Close"));
        }
        {
            QueryDefObject qNul = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", sql)));
            DispatchObject ps = Recover<DispatchObject>(Ok(Get(qNul, "Parameters")));
            Ok(Put(Item(ps, "pI"), "Value", 901));
            Ok(Put(Item(ps, "pV"), "Value", "a\0b"));
            Assert.Equal("a\0b", TextValue(Ok(Get(Item(ps, "pV"), "Value"))));
            Ok(Method(qNul, "Execute", 128));
            Assert.Equal(1, Int32Value(Ok(Get(qNul, "RecordsAffected"))));
            Ok(Method(qNul, "Close"));
        }

        // #1076..#1132: lone surrogates and odd-byte BSTRs store/read Parameter.Value, then fail Execute 3061 with RecordsAffected=0.
        (int Id, byte[] Bytes, string ExpectedReadback)[] badLongTextCases =
        [
            (902, [0x00, 0xD8], "\uD800"),
            (903, [0x00, 0xDC], "\uDC00"),
            (904, [0x41], ""),
            (905, [0x41, 0x00, 0x42, 0x00, 0x43], "AB"),
        ];
        foreach ((int id, byte[] bytes, string expectedReadback) in badLongTextCases)
        {
            QueryDefObject q = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", sql)));
            DispatchObject ps = Recover<DispatchObject>(Ok(Get(q, "Parameters")));
            DispatchObject pV = Item(ps, "pV");
            Ok(Put(Item(ps, "pI"), "Value", id));
            PutRawBstr(pV, bytes);
            Assert.Equal(expectedReadback, TextValue(Ok(Get(pV, "Value"))));
            AssertDaoError(Method(q, "Execute", 128), 3061, "DAO.QueryDef", errorInfo: false, "Too few parameters. Expected 2.");
            Assert.Equal(0, Int32Value(Ok(Get(q, "RecordsAffected"))));
            Ok(Method(q, "Close"));
        }
    }

    private void PutRawBstr(DispatchObject target, byte[] bytes)
    {
        NativeVariant* cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        cell->Vt = (ushort)VarType.Bstr;
        fixed (byte* ptr = bytes)
        {
            cell->Pointer = SysAllocStringByteLen(ptr, (uint)bytes.Length);
        }
        MemberDecl putVal = target.Declaration.Member("Value", InvokeKind.PropertyPut);
        Ok(target.Run(putVal, [(nint)cell]));
    }

    [DllImport("oleaut32.dll")]
    private static extern nint SysAllocStringByteLen(byte* psz, uint len);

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

    private DatabaseObject OpenDao(string sha256)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w27-{Guid.NewGuid():N}.accdb");
        _files.Add(path);
        File.WriteAllBytes(path, ArtifactStore.ForRepository(RepoRoot()).ReadAll(sha256));
        Ok(DatabaseObject.Open(OpenEngine().Engine.DefaultWorkspace, path, exclusive: false, readOnly: false, out DatabaseObject? db));
        Assert.NotNull(db);
        _databases.Add(db!);
        return db!;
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
            case int i:
                cell->Vt = (ushort)VarType.I4;
                cell->Int64 = i;
                break;
            case string str:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(str);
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
        nint raw = RecoverRaw(result);
        _held.Add(raw);
        return ComObject.Recover<T>(raw);
    }

    private static nint RecoverRaw(CallResult result)
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        return result.Scalar.Pointer;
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
