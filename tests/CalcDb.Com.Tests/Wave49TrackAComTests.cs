using System.Runtime.InteropServices;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 49 Track A COM/DAO/ADO parity tests covering retained <c>evidence/r-q67-ready-gate</c> records:
/// <list type="bullet">
/// <item><c>ado-provider-async-and-errors-accdb</c> (<c>de045d3da9.a1</c>): Provider lifecycle,
/// <c>Recordset.Open</c> duplicate-key <c>INSERT</c> (<c>0x80004005</c> / <c>3022</c> / <c>5003022</c>),
/// <c>Connection.Execute</c> <c>adAsyncFetch</c> (33), <c>adAsyncFetchNonBlocking</c> (65),
/// <c>adAsyncExecute | adExecuteNoRecords</c> (145), <c>Recordset.Open</c> <c>adCmdTable | adAsyncExecute</c> (18),
/// async lock-wait timeout (<c>0x80004005</c> / <c>5003218</c>), <c>Cancel()</c>, and <c>Close()</c> while
/// executing (<c>0x800A0E7F</c>).</item>
/// <item><c>ado-fields-meta-and-read-frozen-accdb</c> (<c>407ca4cf1d.a1</c>): <c>fields-meta-expressions</c>
/// <c>e1..e18</c> (including <c>Now() AS e18</c>) across <c>CursorLocation</c> 2 and 3, and <c>CDec(L)</c> (<c>0x80040E14</c> / <c>5003950</c>,
/// <c>State=0</c>, <c>Fields.Count=0</c>, <c>Close() -&gt; 0x800A0E78</c>).</item>
/// <item><c>coll-append-and-enum-mutation-accdb</c> (<c>9757512bd7.a1</c>): draft <c>TableDef</c>/<c>Index</c>/<c>Relation</c>
/// error and retry parity (<c>3264</c>, <c>3125</c>, <c>3366</c>).</item>
/// </list>
/// </summary>
[Collection(AdoAsyncHooksSuite.Name)]
public sealed unsafe class Wave49TrackAComTests : IDisposable
{
    private const string Cat1EmptyAccdb = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8"; // r-cat-1-accdb-empty.accdb
    private const string Ado1bMainAccdb = "612dea90cd639ee52fd6abacf9033b19957eb30aa50f187b3774d50a74e33ea7"; // r-ado-1b-main.accdb
    private const string AdoMiscMainAccdb = "8ce44b486c3496e0903cdeae890bbe83fc1709ca82f353ca7c0175c34a91fbea"; // r-q-ado-misc-main.accdb
    private const string Ado2MiscMainAccdb = "dfe5bf3ce6e08aeb6e9f3b4edb71b33feda26e2cd4b1380709b9bfb6ef642c5b"; // r-q2-ado-misc-main.accdb
    private const string AceProvider = "Microsoft.ACE.OLEDB.12.0";

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA04_9000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly HostBinding _adoBinding = new(unchecked((uint)(0xAD04_9000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<AdoConnectionObject> _connections = [];
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private DBEngineObject? _eng;

    public void Dispose()
    {
        for (int i = _connections.Count - 1; i >= 0; i--)
        {
            if (_connections[i].IsOpen)
            {
                _ = Method(_connections[i], "Cancel");
                _ = Method(_connections[i], "Close");
            }
        }
        for (int i = _databases.Count - 1; i >= 0; i--)
        {
            if (!_databases[i].Closed)
            {
                _ = Method(_databases[i], "Close");
            }
        }
        foreach (nint ptr in _held)
        {
            Marshal.Release(ptr);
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
            try { if (File.Exists(path)) { File.Delete(path); } } catch { }
            string laccdb = Path.ChangeExtension(path, ".laccdb");
            try { if (File.Exists(laccdb)) { File.Delete(laccdb); } } catch { }
        }
    }

    [Fact]
    public void R_q67_ado_provider_and_async_matrix_and_lock_wait_cancel()
    {
        // 1. Provider lifecycle + MSDASQL bare-path IM010 (de045d3da9.a1 calls 50..56) + short-DSN NotModelled.AdoProvider + duplicate-key Recordset.Open INSERT.
        string mainPath = CopyFixture(Ado1bMainAccdb, ".accdb");
        AdoConnectionObject cOdbc = CreateAdoConnection();
        Assert.Equal("MSDASQL", TextValue(Ok(Get(cOdbc, "Provider"))));
        Ok(Put(cOdbc, "ConnectionString", mainPath));
        Failure odbcFail = Fail(Method(cOdbc, "Open", null, null, null, -1));
        Assert.Equal(FailureKind.Ado, odbcFail.Kind);
        Assert.Equal(unchecked((int)0x80004005), odbcFail.Scode);
        Assert.Equal("Microsoft OLE DB Provider for ODBC Drivers", odbcFail.Source);
        Assert.Equal("[Microsoft][ODBC Driver Manager] Data source name too long", odbcFail.Description);
        Assert.Equal(0, Int32Value(Ok(Get(cOdbc, "State"))));
        DispatchObject odbcErr0 = Item(Recover<DispatchObject>(Ok(Get(cOdbc, "Errors"))), 0);
        Assert.Equal("IM010", TextValue(Ok(Get(odbcErr0, "SQLState"))));
        Ok(Put(cOdbc, "ConnectionString", "ShortDsnName"));
        Assert.Equal(FailureKind.NotModelled, Fail(Method(cOdbc, "Open", null, null, null, -1)).Kind);

        AdoConnectionObject cAce = OpenAdoPath(mainPath);
        AdoRecordsetObject rsDup = CreateAdoRecordset();
        Failure dupFail = Fail(Method(rsDup, "Open", "INSERT INTO T (Code) VALUES ('a1')", cAce, 0, 1, 1));
        Assert.Equal(FailureKind.Ado, dupFail.Kind);
        Assert.Equal(unchecked((int)0x80004005), dupFail.Scode);
        Assert.Equal(5003022, dupFail.HelpContext);
        Assert.Equal(0, Int32Value(Ok(Get(rsDup, "State"))));
        DispatchObject dupErr0 = Item(Recover<DispatchObject>(Ok(Get(cAce, "Errors"))), 0);
        Assert.Equal("3022", TextValue(Ok(Get(dupErr0, "SQLState"))));
        Assert.Equal(-105121349, Int32Value(Ok(Get(dupErr0, "NativeError"))));
        Ok(Method(cAce, "Close"));

        // 2. async-flag-matrix (de045d3da9.a1 calls 186..218): Options 33, 65, 145, and Recordset.Open 18.
        string miscPath = CopyFixture(AdoMiscMainAccdb, ".accdb");
        AdoConnectionObject cm = OpenAdoPath(miscPath);
        const string joinSql = "SELECT COUNT(*) AS Cnt FROM K AS a, K AS b, K AS c";

        AdoRecordsetObject ef1 = Recover<AdoRecordsetObject>(Ok(Method(cm, "Execute", joinSql, null, 33)));
        Assert.Equal(1, Int32Value(Ok(Get(cm, "State"))));
        Assert.Equal(1, Int32Value(Ok(Get(ef1, "State"))));
        Ok(Method(ef1, "Close"));

        AdoRecordsetObject ef2 = Recover<AdoRecordsetObject>(Ok(Method(cm, "Execute", joinSql, null, 65)));
        Assert.Equal(1, Int32Value(Ok(Get(cm, "State"))));
        Assert.Equal(1, Int32Value(Ok(Get(ef2, "State"))));
        Ok(Method(ef2, "Close"));

        using (CalcDb.Com.Ado.AdoAsyncTestHooks.PauseScope actionGate = CalcDb.Com.Ado.AdoAsyncTestHooks.PauseAsyncCompletion())
        {
            CallResult exec145 = Ok(Method(cm, "Execute", "UPDATE K SET L = L WHERE ID <= 2", null, 145));
            Assert.True(exec145.HasScalar && (VarType)exec145.Scalar.Vt == VarType.Dispatch && exec145.Scalar.Pointer == 0);
            Assert.Equal(5, Int32Value(Ok(Get(cm, "State"))));
            actionGate.Release();
        }
        PollConnectionReady(cm, 15_000);
        Assert.Equal(1, Int32Value(Ok(Get(cm, "State"))));

        AdoRecordsetObject rm2 = CreateAdoRecordset();
        using (CalcDb.Com.Ado.AdoAsyncTestHooks.PauseScope openGate = CalcDb.Com.Ado.AdoAsyncTestHooks.PauseAsyncCompletion())
        {
            Ok(Method(rm2, "Open", "K", cm, 1, 1, 18));
            Assert.Equal(4, Int32Value(Ok(Get(rm2, "State"))));
            Failure doubleOpenFail = Fail(Method(rm2, "Open", "K", cm, 1, 1, 18));
            Assert.Equal(unchecked((int)0x800A0E7F), doubleOpenFail.Scode);
            openGate.Release();
        }
        PollRecordsetReady(rm2, 15_000);
        Assert.Equal(1, Int32Value(Ok(Get(rm2, "State"))));
        Ok(Method(rm2, "Close"));
        Ok(Method(cm, "Close"));

        // 3. async-lock-wait-cancel (de045d3da9.a1 calls 235..260): timeout 3218, Cancel(), Close() -> 0x800A0E7F.
        string lockPath = CopyFixture(Ado2MiscMainAccdb, ".accdb");
        AdoConnectionObject locker = OpenAdoPath(lockPath);
        AdoConnectionObject cl = OpenAdoPath(lockPath);
        try
        {
            _ = Int32Value(Ok(Method(locker, "BeginTrans")));
            _ = Ok(Method(locker, "Execute", "UPDATE K SET L = L + 1 WHERE ID = 1", null, 129));

            using (CalcDb.Com.Ado.AdoAsyncTestHooks.PauseScope lockGate1 = CalcDb.Com.Ado.AdoAsyncTestHooks.PauseAsyncCompletion())
            {
                CallResult lockExec1 = Ok(Method(cl, "Execute", "UPDATE K SET L = L + 10 WHERE ID = 1", null, 145));
                Assert.True(lockExec1.HasScalar && (VarType)lockExec1.Scalar.Vt == VarType.Dispatch && lockExec1.Scalar.Pointer == 0);
                Assert.Equal(5, Int32Value(Ok(Get(cl, "State"))));
                Thread.Sleep(250);
                Assert.Equal(5, Int32Value(Ok(Get(cl, "State"))));
                lockGate1.Release();
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            CallResult lockState = default;
            while (sw.ElapsedMilliseconds < 30_000)
            {
                lockState = Get(cl, "State");
                if (lockState.Failure is not null || Int32Value(lockState) != 5)
                {
                    break;
                }
                Thread.Sleep(40);
            }
            Failure lockFail = Fail(lockState);
            Assert.Equal(unchecked((int)0x80004005), lockFail.Scode);
            Assert.Equal(5003218, lockFail.HelpContext);
            Assert.Equal("Could not update; currently locked.", lockFail.Description);
            Assert.Equal(1, Int32Value(Ok(Get(cl, "State"))));
            DispatchObject clErrs1 = Recover<DispatchObject>(Ok(Get(cl, "Errors")));
            Assert.Equal(1, Int32Value(Ok(Get(clErrs1, "Count"))));
            Assert.Equal(unchecked((int)0x80004005), Int32Value(Ok(Get(Item(clErrs1, 0), "Number"))));

            using (CalcDb.Com.Ado.AdoAsyncTestHooks.PauseScope lockGate2 = CalcDb.Com.Ado.AdoAsyncTestHooks.PauseAsyncCompletion())
            {
                _ = Ok(Method(cl, "Execute", "UPDATE K SET L = L + 20 WHERE ID = 1", null, 145));
                Assert.Equal(5, Int32Value(Ok(Get(cl, "State"))));
                Ok(Method(cl, "Cancel"));
                lockGate2.Release();
            }
            Assert.Equal(1, Int32Value(Ok(Get(cl, "State"))));
            Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(cl, "Errors"))), "Count"))));

            using (CalcDb.Com.Ado.AdoAsyncTestHooks.PauseScope lockGate3 = CalcDb.Com.Ado.AdoAsyncTestHooks.PauseAsyncCompletion())
            {
                _ = Ok(Method(cl, "Execute", "UPDATE K SET L = L + 30 WHERE ID = 1", null, 145));
                Assert.Equal(5, Int32Value(Ok(Get(cl, "State"))));
                Assert.Equal(unchecked((int)0x800A0E7F), Fail(Method(cl, "BeginTrans")).Scode);
                Assert.Equal(unchecked((int)0x800A0E7F), Fail(Method(cl, "OpenSchema", 20)).Scode);
                AdoRecordsetObject guardRs = CreateAdoRecordset();
                Assert.Equal(unchecked((int)0x800A0E7F), Fail(Method(guardRs, "Open", "K", cl, 1, 1, 2)).Scode);
                Failure closeWhileAsync = Fail(Method(cl, "Close"));
                Assert.Equal(FailureKind.Ado, closeWhileAsync.Kind);
                Assert.Equal(unchecked((int)0x800A0E7F), closeWhileAsync.Scode);
                Assert.Equal(1240660, closeWhileAsync.HelpContext);
                Assert.Equal("ADODB.Connection", closeWhileAsync.Source);
                Assert.Equal("Operation cannot be performed while executing asynchronously.", closeWhileAsync.Description);

                Ok(Method(cl, "Cancel"));
                lockGate3.Release();
            }
            Ok(Method(cl, "Close"));
            Ok(Method(locker, "RollbackTrans"));
            Ok(Method(locker, "Close"));
        }
        finally
        {
            if (cl.IsOpen) { _ = Method(cl, "Cancel"); _ = Method(cl, "Close"); }
            if (locker.IsOpen) { _ = Method(locker, "Close"); }
        }
    }

    [Fact]
    public void R_q67_ado_fields_meta_and_dao_enum_draft_retry()
    {
        // 1. fields-meta-expressions (407ca4cf1d.a1 calls 15..59, r-ado-1b calls 15..19, 32..36): e1..e18 identical metadata across CursorLocation 2 & 3, CDec(L) 3075.
        var fixedNow = new DateTime(2026, 4, 5, 13, 45, 29, 0);
        using IDisposable clock = CalcDb.Expressions.ExpressionProgram.PushClock(() => fixedNow);
        string path = CopyFixture(Ado1bMainAccdb, ".accdb");
        AdoConnectionObject cn = OpenAdoPath(path);
        const string sql18 = "SELECT L + 1 AS e1, L * 1.5 AS e2, D / 2 AS e3, S & 'x' AS e4, Len(S) AS e5, "
            + "IIf(L > 15, 'a', 'b') AS e6, CCur(L) AS e7, CDbl(L) AS e8, CInt(L) AS e9, CBool(L) AS e10, "
            + "CDate(0) AS e11, Null AS e12, 1 AS e13, 1.5 AS e14, 'lit' AS e15, #2024-01-02# AS e16, "
            + "True AS e17, Now() AS e18 FROM T WHERE ID = 1";
        foreach ((int loc, int cur) in new[] { (2, 0), (3, 3) })
        {
            AdoRecordsetObject rs18 = CreateAdoRecordset();
            Ok(Put(rs18, "CursorLocation", loc));
            Ok(Method(rs18, "Open", sql18, cn, cur, 1, 1));
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs18, "Fields")));
            Assert.Equal(18, Int32Value(Ok(Get(flds, "Count"))));
            DispatchObject e18 = Item(flds, 17);
            Assert.Equal("e18", TextValue(Ok(Get(e18, "Name"))));
            Assert.Equal(7, Int32Value(Ok(Get(e18, "Type"))));
            Assert.Equal(8, Int32Value(Ok(Get(e18, "DefinedSize"))));
            Assert.Equal(255, (byte)Ok(Get(e18, "Precision")).Scalar.Int64);
            Assert.Equal(255, (byte)Ok(Get(e18, "NumericScale")).Scalar.Int64);
            Assert.Equal(114, Int32Value(Ok(Get(e18, "Attributes"))));
            Assert.Equal(8, Int32Value(Ok(Get(e18, "ActualSize"))));
            Ok(Method(rs18, "Close"));

            AdoRecordsetObject x3s = CreateAdoRecordset();
            Ok(Put(x3s, "CursorLocation", loc));
            Failure decFail = Fail(Method(x3s, "Open", "SELECT CDec(L) AS x1 FROM T WHERE ID = 1", cn, cur, 1, 1));
            Assert.Equal(unchecked((int)0x80040E14), decFail.Scode);
            Assert.Equal(5003950, decFail.HelpContext);
            Assert.Equal(0, Int32Value(Ok(Get(x3s, "State"))));
            Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(x3s, "Fields"))), "Count"))));
            Failure closedFail = Fail(Method(x3s, "Close"));
            Assert.Equal(unchecked((int)0x800A0E78), closedFail.Scode);
        }
        Ok(Method(cn, "Close"));

        // 2. coll-append-and-enum-mutation-accdb (9757512bd7.a1): draft TableDef/Index/Relation errors + retry & message constants.
        string emptyPath = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(emptyPath, readOnly: false);
        Ok(Method(db, "Execute", "CREATE TABLE Parent (ID COUNTER CONSTRAINT PK_P PRIMARY KEY, N LONG)", 128));
        Ok(Method(db, "Execute", "CREATE TABLE ChildSql (ID LONG, Pid LONG)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Parent (N) VALUES (1)", 128));
        DispatchObject tdefs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));

        DispatchObject tChild = Item(tdefs, "ChildSql");
        DispatchObject ixs = Recover<DispatchObject>(Ok(Get(tChild, "Indexes")));
        DispatchObject ixDraft = Recover<DispatchObject>(Ok(Method(tChild, "CreateIndex", "IX_ChildSql")));
        Assert.Equal(3264, Fail(Method(ixs, "Append", ixDraft)).Number);
        DispatchObject ixFld = Recover<DispatchObject>(Ok(Method(ixDraft, "CreateField", "ID")));
        Ok(Method(Recover<DispatchObject>(Ok(Get(ixDraft, "Fields"))), "Append", ixFld));
        Ok(Method(ixs, "Append", ixDraft));

        DispatchObject rels = Recover<DispatchObject>(Ok(Get(db, "Relations")));
        DispatchObject relDraft = Recover<DispatchObject>(Ok(Method(db, "CreateRelation", "Rel_P_ChildSql", "Parent", "ChildSql")));
        Assert.Equal(3366, Fail(Method(rels, "Append", relDraft)).Number);
        DispatchObject relFld = Recover<DispatchObject>(Ok(Method(relDraft, "CreateField", "ID")));
        Ok(Put(relFld, "ForeignName", "Pid"));
        Ok(Method(Recover<DispatchObject>(Ok(Get(relDraft, "Fields"))), "Append", relFld));
        Ok(Method(rels, "Append", relDraft));

        DispatchObject dr1 = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "Dr1")));
        Assert.Equal(3264, Fail(Method(tdefs, "Append", dr1)).Number);
        DispatchObject f1 = Recover<DispatchObject>(Ok(Method(dr1, "CreateField", "ID", 4)));
        Ok(Method(Recover<DispatchObject>(Ok(Get(dr1, "Fields"))), "Append", f1));
        Ok(Method(tdefs, "Append", dr1));

        DispatchObject dr2 = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "bad!name")));
        DispatchObject f2 = Recover<DispatchObject>(Ok(Method(dr2, "CreateField", "ID", 4)));
        Ok(Method(Recover<DispatchObject>(Ok(Get(dr2, "Fields"))), "Append", f2));
        Assert.Equal(3125, Fail(Method(tdefs, "Append", dr2)).Number);
        Ok(Put(dr2, "Name", "Dr2Fixed"));
        Ok(Method(tdefs, "Append", dr2));

        Assert.Equal("Could not read the record; currently locked by another user.", DaoErrors.RecordLockedRead);
        Assert.Equal("Could not lock table 'Big'; currently in use by user 'admin' on machine 'PC'.", DaoErrors.TableLockedByUser("Big", "admin", "PC"));
    }

    private void PollConnectionReady(AdoConnectionObject cn, int timeoutMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Int32Value(Ok(Get(cn, "State"))) == 5 && sw.ElapsedMilliseconds < timeoutMs)
        {
            Thread.Sleep(20);
        }
    }

    private void PollRecordsetReady(AdoRecordsetObject rs, int timeoutMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Int32Value(Ok(Get(rs, "State"))) == 4 && sw.ElapsedMilliseconds < timeoutMs)
        {
            Thread.Sleep(20);
        }
    }

    private string CopyFixture(string sha256, string extension)
    {
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());
        string dst = Path.Combine(Path.GetTempPath(), $"calcdb-w49-{Guid.NewGuid():N}{extension}");
        File.WriteAllBytes(dst, store.ReadAll(sha256));
        _files.Add(dst);
        return dst;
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

    private DatabaseObject OpenDaoPath(string path, bool readOnly)
    {
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "OpenDatabase", path, false, readOnly)));
        _databases.Add(db);
        return db;
    }

    private AdoConnectionObject CreateAdoConnection()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        AdoConnectionObject cn = ComObject.Recover<AdoConnectionObject>(ptr);
        _connections.Add(cn);
        return cn;
    }

    private AdoConnectionObject OpenAdoPath(string path)
    {
        AdoConnectionObject cn = CreateAdoConnection();
        Ok(Method(cn, "Open", $"Provider={AceProvider};Data Source={path};", "", "", -1));
        return cn;
    }

    private AdoRecordsetObject CreateAdoRecordset()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoRecordsetObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        return ComObject.Recover<AdoRecordsetObject>(ptr);
    }

    private DispatchObject Item(DispatchObject collection, object key) =>
        Recover<DispatchObject>(Ok(Get(collection, "Item", key)));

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
            if (args[i] is not null)
            {
                cells[i] = AllocArg(args[i]);
            }
        }
        return target.Run(decl, cells);
    }

    private nint AllocArg(object? value)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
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

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add(result.Scalar.Pointer);
        return obj;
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

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Marshal.PtrToStringBSTR(v.Pointer);
        result.ReleaseUntaken();
        return text;
    }

    private static int Int32Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int val = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return val;
    }
}
