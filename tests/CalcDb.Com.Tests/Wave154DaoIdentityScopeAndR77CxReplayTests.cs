using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 154 Track 1 COM DAO parity tests:
/// <list type="bullet">
/// <item>Workspace-scoped DAO <c>@@IDENTITY</c> persistence across <c>Database.Close()</c> -&gt; <c>DBEngine.OpenDatabase()</c>
/// on the same ACCDB file in the default Workspace (<c>evidence/r-q55-cat-pct/ddl-alter-col-counter-accdb</c>
/// <c>r-q55-cat-pct-ddl-alter-col-counter-accdb-v2.a1</c> calls 6-65;
/// <c>evidence/r-q76-lab-ready-gate/union-null-param-and-insert-note-coercion</c> <c>b14a7ad016.a1</c> calls 79-102).</item>
/// <item>Negative boundaries for unrecorded cross-handle, cross-workspace, MDB, read-only reopen, concurrent handle,
/// and post-<c>DBEngine</c>-release <c>@@IDENTITY</c> scopes.</item>
/// <item>Full DAO COM replay of <c>evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr</c>
/// (<c>354891b4ce.a1</c> calls 17-111: <c>TCx</c> with Attachment + MVF + AppendOnly Memo + <c>DELETE</c> +
/// <c>CompactDatabase</c> + read-only verification <c>SELECT</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave154DaoIdentityScopeAndR77CxReplayTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion40 = 64;
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;

    private static long s_nextBindingId = 0xDA0_1540_0000;

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w154-com-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            if (_held[i] != 0)
            {
                Marshal.Release(_held[i]);
            }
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
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private (DBEngineObject Engine, nint Ptr, HostBinding Binding) CreateEngine(HostBinding? explicitBinding = null)
    {
        HostBinding binding = explicitBinding ?? new HostBinding(
            unchecked((ulong)Interlocked.Increment(ref s_nextBindingId)),
            Standalone: true,
            0, 0, 0, 0, 0);
        nint engine;
        Assert.Equal(0, DBEngineObject.Create(binding, 0, NativeRoute.IidIDispatch, &engine));
        _held.Add(engine);
        DBEngineObject obj = ComObject.Recover<DBEngineObject>(engine);
        _ptrs[obj] = engine;
        return (obj, engine, binding);
    }

    private void ReleaseEngineNow(nint enginePtr)
    {
        int idx = _held.LastIndexOf(enginePtr);
        Assert.True(idx >= 0);
        _held[idx] = 0;
        Marshal.Release(enginePtr);
    }

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case null:
                v->Vt = (ushort)VarType.Empty;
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
            case DispatchObject obj:
                nint ptr = _ptrs[obj];
                Marshal.AddRef(ptr);
                _held.Add(ptr);
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = ptr;
                break;
        }
        _cells.Add((nint)v);
        return (nint)v;
    }

    private CallResult Get(DispatchObject target, string member, params object?[] args) =>
        target.Run(target.Declaration.Member(member, InvokeKind.PropertyGet), [.. args.Select(Arg)]);

    private CallResult Put(DispatchObject target, string member, params object?[] args) =>
        target.Run(target.Declaration.Member(member, InvokeKind.PropertyPut), [.. args.Select(Arg)]);

    private CallResult Method(DispatchObject target, string member, params object?[] args)
    {
        MemberDecl decl = target.Declaration.Member(member, InvokeKind.Method);
        int count = Math.Max(args.Length, decl.Parameters.Count);
        nint[] padded = new nint[count];
        for (int i = 0; i < args.Length; i++)
        {
            padded[i] = Arg(args[i]);
        }
        return target.Run(decl, padded);
    }

    private T As<T>(CallResult r) where T : ComObject
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        nint ptr = r.OwnsScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        _held.Add(ptr);
        T obj = ComObject.Recover<T>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private static int IntOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant cell = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        int v = cell.Type switch
        {
            VarType.I2 => (short)cell.Int64,
            VarType.I4 => (int)cell.Int64,
            _ => (int)cell.Int64,
        };
        r.ReleaseUntaken();
        return v;
    }

    private static string TextOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        nint ptr = r.HasScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        string s = Marshal.PtrToStringBSTR(ptr);
        r.ReleaseUntaken();
        return s;
    }

    private static bool BoolOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        bool v = (r.HasScalar ? r.Scalar.Int64 : r.Value!.Pointer->Int64) != 0;
        r.ReleaseUntaken();
        return v;
    }

    private static void AssertDaoError(CallResult r, int expectedNumber, string expectedSource)
    {
        Assert.NotNull(r.Failure);
        Assert.Equal(FailureKind.Dao, r.Failure!.Kind);
        Assert.Equal(expectedNumber, r.Failure.Number);
        Assert.Equal(expectedSource, r.Failure.Source);
    }

    private static void AssertNotModelled(CallResult r, string expectedToken)
    {
        Assert.NotNull(r.Failure);
        Assert.Equal(FailureKind.NotModelled, r.Failure!.Kind);
        Assert.Contains(expectedToken, r.Failure.Description, StringComparison.Ordinal);
    }

    private int ReadDaoIdentity(DatabaseObject db, string sql = "SELECT @@IDENTITY")
    {
        IdentityRecordsetObject rs = As<IdentityRecordsetObject>(Method(db, "OpenRecordset", sql, 4));
        IdentityFieldsObject fs = As<IdentityFieldsObject>(Get(rs, "Fields"));
        IdentityFieldObject f = As<IdentityFieldObject>(Get(fs, "Item", 0));
        int value = IntOf(Get(f, "Value"));
        Assert.Null(Method(rs, "Close").Failure);
        return value;
    }

    [Fact]
    public void R55_ddl_alter_col_counter_persists_dao_identity_across_close_and_reopen_and_failed_3022()
    {
        // Replays evidence/r-q55-cat-pct/ddl-alter-col-counter-accdb (r-q55-cat-pct-ddl-alter-col-counter-accdb-v2.a1 calls 6-65).
        (DBEngineObject eng, _, _) = CreateEngine();
        string path = Path.Combine(_dir, "r55-counter.accdb");

        DatabaseObject db0 = As<DatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        Assert.Null(Method(db0, "Execute", "CREATE TABLE T1 (ID COUNTER CONSTRAINT PK_T1 PRIMARY KEY, V TEXT(10))", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Execute", "INSERT INTO T1 (V) VALUES ('a')", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Execute", "CREATE TABLE T2 (ID COUNTER CONSTRAINT PK_T2 PRIMARY KEY, V TEXT(10))", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Execute", "INSERT INTO T2 (V) VALUES ('a')", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Execute", "CREATE TABLE T3 (ID LONG CONSTRAINT PK_T3 PRIMARY KEY, V TEXT(10))", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Execute", "INSERT INTO T3 VALUES (1, 'a')", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Close").Failure);

        DatabaseObject db = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        Assert.Null(Method(db, "Execute", "ALTER TABLE T1 ALTER COLUMN ID COUNTER", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "ALTER TABLE T2 ALTER COLUMN ID COUNTER(50, 3)", DbFailOnError).Failure);
        AssertDaoError(Method(db, "Execute", "ALTER TABLE T3 ALTER COLUMN ID COUNTER", DbFailOnError), 3259, "DAO.Database");

        // Call 38: INSERT fails DAO 3022; calls 39-42: SELECT @@IDENTITY returns 1 (persisted from db0), NOT 0.
        AssertDaoError(Method(db, "Execute", "INSERT INTO T1 (V) VALUES ('b')", DbFailOnError), 3022, "DAO.Database");
        Assert.Equal(1, ReadDaoIdentity(db));

        // Calls 47-51 & 56-60: T2 inserts produce 50 and 53.
        Assert.Null(Method(db, "Execute", "INSERT INTO T2 (V) VALUES ('b')", DbFailOnError).Failure);
        Assert.Equal(50, ReadDaoIdentity(db));
        Assert.Null(Method(db, "Execute", "INSERT INTO T2 (V) VALUES ('c')", DbFailOnError).Failure);
        Assert.Equal(53, ReadDaoIdentity(db));
        Assert.Null(Method(db, "Close").Failure);
    }

    [Fact]
    public void R76_dao_identity_persists_across_close_reopen_update_and_failed_insert()
    {
        // Replays evidence/r-q76-lab-ready-gate/union-null-param-and-insert-note-coercion (b14a7ad016.a1 calls 3-102).
        (DBEngineObject eng, _, _) = CreateEngine();
        string path = Path.Combine(_dir, "r76-q4.accdb");

        DatabaseObject d0 = As<DatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        Assert.Null(Method(d0, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG, Tag TEXT(20))", DbFailOnError).Failure);
        Assert.Null(Method(d0, "Execute", "INSERT INTO T VALUES (1, 10, 'a')", DbFailOnError).Failure);
        Assert.Null(Method(d0, "Execute", "CREATE TABLE AutoT (AId COUNTER CONSTRAINT PK_AutoT PRIMARY KEY, Title TEXT(20))", DbFailOnError).Failure);
        Assert.Null(Method(d0, "Close").Failure);

        DatabaseObject db = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        Assert.Null(Method(db, "Execute", "INSERT INTO AutoT (Title) VALUES ('r1')", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO AutoT (Title) VALUES ('r2')", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO AutoT (Title) VALUES ('r3')", DbFailOnError).Failure);
        Assert.Equal(3, ReadDaoIdentity(db, "SELECT @@IDENTITY AS IdBeforeClose"));
        Assert.Null(Method(db, "Close").Failure);

        // Calls 92-100: reopen on same DBEngine preserves @@IDENTITY = 3 across reopen, UPDATE, and failed 3134 INSERT.
        DatabaseObject db2 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        Assert.Equal(3, ReadDaoIdentity(db2, "SELECT @@IDENTITY AS IdAfterReopen"));
        Assert.Null(Method(db2, "Execute", "UPDATE T SET V = 11 WHERE ID = 1", DbFailOnError).Failure);
        AssertDaoError(Method(db2, "Execute", "INSERT INTO MissingTbl (ID, NOTE) VALUES (1, 'x')", DbFailOnError), 3134, "DAO.Database");
        Assert.Equal(3, ReadDaoIdentity(db2, "SELECT @@IDENTITY AS IdAfterUpdAndFail"));
        Assert.Null(Method(db2, "Close").Failure);
    }

    [Fact]
    public void Dao_identity_scope_refuses_unrecorded_cross_handle_cross_workspace_mdb_and_post_release_neighbours()
    {
        // 1. Fresh DBEngine starts at 0 (r-q83-ready-gate/select-identity-dao-and-ado-accdb 30b822f478.a1 calls 12-23).
        (DBEngineObject eng, nint engPtr, HostBinding binding) = CreateEngine();
        string pathA = Path.Combine(_dir, "scope-a.accdb");
        string pathB = Path.Combine(_dir, "scope-b.accdb");
        string mdbPath = Path.Combine(_dir, "scope-m.mdb");

        DatabaseObject dbA = As<DatabaseObject>(Method(eng, "CreateDatabase", pathA, DbLangGeneral, DbVersion120));
        Assert.Null(Method(dbA, "Execute", "CREATE TABLE Items (ID COUNTER PRIMARY KEY, V TEXT(10))", DbFailOnError).Failure);
        Assert.Equal(0, ReadDaoIdentity(dbA));
        Assert.Null(Method(dbA, "Execute", "INSERT INTO Items (V) VALUES ('a1')", DbFailOnError).Failure);
        Assert.Equal(1, ReadDaoIdentity(dbA));

        // 2. Concurrent second Database handle on the same Workspace refuses by name, and stays refused even after dbA closes
        //    (Gate 4 Finding 3: concurrent-open-then-close is NOT close-then-reopen).
        DatabaseObject dbAConcurrent = As<DatabaseObject>(Method(eng, "OpenDatabase", pathA, false, false));
        AssertNotModelled(Method(dbAConcurrent, "OpenRecordset", "SELECT @@IDENTITY", 4), "NotModelled.IdentityCrossDatabaseScope");

        // 3. Second Workspace created via CreateWorkspace refuses by name while Workspaces(0) has recorded an AutoNumber,
        //    and after Ws2 records its own AutoNumber, Workspaces(0) also refuses cross-workspace scope until it inserts again.
        WorkspaceObject ws2 = As<WorkspaceObject>(Method(eng, "CreateWorkspace", "Ws2", "admin", "", 2));
        DatabaseObject dbWs2 = As<DatabaseObject>(Method(ws2, "OpenDatabase", pathA, false, false));
        AssertNotModelled(Method(dbWs2, "OpenRecordset", "SELECT @@IDENTITY", 4), "NotModelled.IdentityCrossWorkspaceScope");
        Assert.Null(Method(dbWs2, "Execute", "INSERT INTO Items (V) VALUES ('ws2')", DbFailOnError).Failure);
        Assert.Equal(2, ReadDaoIdentity(dbWs2));
        AssertNotModelled(Method(dbA, "OpenRecordset", "SELECT @@IDENTITY", 4), "NotModelled.IdentityCrossWorkspaceScope");
        Assert.Null(Method(dbWs2, "Close").Failure);
        Assert.Null(Method(ws2, "Close").Failure);
        Assert.Null(Method(dbA, "Execute", "INSERT INTO Items (V) VALUES ('a2')", DbFailOnError).Failure);
        Assert.Equal(3, ReadDaoIdentity(dbA));

        Assert.Null(Method(dbA, "Close").Failure);
        // dbAConcurrent was opened BEFORE dbA closed -> still refuses even though dbA is now closed and dbAConcurrent is sole open handle.
        AssertNotModelled(Method(dbAConcurrent, "OpenRecordset", "SELECT @@IDENTITY", 4), "NotModelled.IdentityCrossDatabaseScope");
        Assert.Null(Method(dbAConcurrent, "Close").Failure);

        // 4. Read-only reopen and exclusive reopen of same ACCDB both refuse by name (Gate 4 Finding 3).
        DatabaseObject dbARo = As<DatabaseObject>(Method(eng, "OpenDatabase", pathA, false, true));
        AssertNotModelled(Method(dbARo, "OpenRecordset", "SELECT @@IDENTITY", 4), "NotModelled.IdentityCrossDatabaseScope");
        Assert.Null(Method(dbARo, "Close").Failure);

        DatabaseObject dbAExcl = As<DatabaseObject>(Method(eng, "OpenDatabase", pathA, true, false));
        AssertNotModelled(Method(dbAExcl, "OpenRecordset", "SELECT @@IDENTITY", 4), "NotModelled.IdentityCrossDatabaseScope");
        Assert.Null(Method(dbAExcl, "Close").Failure);

        // 5. Different file opened on same Workspace without intervening insert refuses by name;
        //    inserting into the new file updates LastIdentity to that handle (matching auto-compact-accdb / compact-counters).
        DatabaseObject dbB = As<DatabaseObject>(Method(eng, "CreateDatabase", pathB, DbLangGeneral, DbVersion120));
        Assert.Null(Method(dbB, "Execute", "CREATE TABLE Items (ID COUNTER PRIMARY KEY, V TEXT(10))", DbFailOnError).Failure);
        AssertNotModelled(Method(dbB, "OpenRecordset", "SELECT @@IDENTITY", 4), "NotModelled.IdentityCrossDatabaseScope");
        Assert.Null(Method(dbB, "Execute", "INSERT INTO Items (V) VALUES ('b1')", DbFailOnError).Failure);
        Assert.Equal(1, ReadDaoIdentity(dbB));
        Assert.Null(Method(dbB, "Close").Failure);

        // 6. Jet 4 MDB close-and-reopen refuses by name.
        DatabaseObject mdb1 = As<DatabaseObject>(Method(eng, "CreateDatabase", mdbPath, DbLangGeneral, DbVersion40));
        Assert.Null(Method(mdb1, "Execute", "CREATE TABLE Items (ID COUNTER PRIMARY KEY, V TEXT(10))", DbFailOnError).Failure);
        Assert.Null(Method(mdb1, "Execute", "INSERT INTO Items (V) VALUES ('m1')", DbFailOnError).Failure);
        Assert.Equal(1, ReadDaoIdentity(mdb1));
        Assert.Null(Method(mdb1, "Close").Failure);
        DatabaseObject mdb2 = As<DatabaseObject>(Method(eng, "OpenDatabase", mdbPath, false, false));
        AssertNotModelled(Method(mdb2, "OpenRecordset", "SELECT @@IDENTITY", 4), "NotModelled.IdentityCrossDatabaseScope");
        Assert.Null(Method(mdb2, "Close").Failure);

        // 7. Non-default Workspace close-and-reopen refuses by name.
        (DBEngineObject engWs, _, _) = CreateEngine();
        WorkspaceObject wsCustom = As<WorkspaceObject>(Method(engWs, "CreateWorkspace", "WsCustom", "admin", "", 2));
        string wsPath = Path.Combine(_dir, "scope-ws.accdb");
        DatabaseObject wsDb1 = As<DatabaseObject>(Method(wsCustom, "CreateDatabase", wsPath, DbLangGeneral, DbVersion120));
        Assert.Null(Method(wsDb1, "Execute", "CREATE TABLE Items (ID COUNTER PRIMARY KEY, V TEXT(10))", DbFailOnError).Failure);
        Assert.Null(Method(wsDb1, "Execute", "INSERT INTO Items (V) VALUES ('w1')", DbFailOnError).Failure);
        Assert.Equal(1, ReadDaoIdentity(wsDb1));
        Assert.Null(Method(wsDb1, "Close").Failure);
        DatabaseObject wsDb2 = As<DatabaseObject>(Method(wsCustom, "OpenDatabase", wsPath, false, false));
        AssertNotModelled(Method(wsDb2, "OpenRecordset", "SELECT @@IDENTITY", 4), "NotModelled.IdentityCrossDatabaseScope");
        Assert.Null(Method(wsDb2, "Close").Failure);
        Assert.Null(Method(wsCustom, "Close").Failure);

        // 8. Releasing all DBEngine references and recreating DBEngine on the same apartment refuses with
        //    IdentityAfterEngineRelease (taking precedence over IdentityCrossWorkspaceScope even if a custom Workspace recorded last; Gate 4 Finding 4).
        ReleaseEngineNow(engPtr);
        (DBEngineObject eng2, _, _) = CreateEngine(binding);
        DatabaseObject dbAfterRelease = As<DatabaseObject>(Method(eng2, "OpenDatabase", pathB, false, false));
        AssertNotModelled(Method(dbAfterRelease, "OpenRecordset", "SELECT @@IDENTITY", 4), "NotModelled.IdentityAfterEngineRelease");
        Assert.Null(Method(dbAfterRelease, "Close").Failure);

        (DBEngineObject engWsRel, nint engWsRelPtr, HostBinding wsRelBinding) = CreateEngine();
        WorkspaceObject wsRelCustom = As<WorkspaceObject>(Method(engWsRel, "CreateWorkspace", "WsRel", "admin", "", 2));
        DatabaseObject wsRelDb = As<DatabaseObject>(Method(wsRelCustom, "OpenDatabase", pathB, false, false));
        Assert.Null(Method(wsRelDb, "Execute", "INSERT INTO Items (V) VALUES ('rel')", DbFailOnError).Failure);
        Assert.Equal(2, ReadDaoIdentity(wsRelDb));
        Assert.Null(Method(wsRelDb, "Close").Failure);
        Assert.Null(Method(wsRelCustom, "Close").Failure);
        ReleaseEngineNow(engWsRelPtr);
        (DBEngineObject engWsRel2, _, _) = CreateEngine(wsRelBinding);
        DatabaseObject dbDefaultAfterWsRel = As<DatabaseObject>(Method(engWsRel2, "OpenDatabase", pathB, false, false));
        AssertNotModelled(Method(dbDefaultAfterWsRel, "OpenRecordset", "SELECT @@IDENTITY", 4), "NotModelled.IdentityAfterEngineRelease");
        Assert.Null(Method(dbDefaultAfterWsRel, "Close").Failure);

        // 9. Explicit AutoNumber AddNew+Update preserves NotModelled.IdentityAfterExplicitAutoNumberAddNew across reopen.
        (DBEngineObject engExp, _, _) = CreateEngine();
        string expPath = Path.Combine(_dir, "scope-explicit.accdb");
        DatabaseObject expDb1 = As<DatabaseObject>(Method(engExp, "CreateDatabase", expPath, DbLangGeneral, DbVersion120));
        Assert.Null(Method(expDb1, "Execute", "CREATE TABLE Items (ID COUNTER PRIMARY KEY, V TEXT(10))", DbFailOnError).Failure);
        RecordsetObject rs = As<RecordsetObject>(Method(expDb1, "OpenRecordset", "Items", 2));
        Assert.Null(Method(rs, "AddNew").Failure);
        FieldsObject rsFlds = As<FieldsObject>(Get(rs, "Fields"));
        Assert.Null(Put(As<FieldObject>(Get(rsFlds, "Item", "ID")), "Value", 42).Failure);
        Assert.Null(Put(As<FieldObject>(Get(rsFlds, "Item", "V")), "Value", "x").Failure);
        Assert.Null(Method(rs, "Update").Failure);
        Assert.Null(Method(rs, "Close").Failure);
        Assert.Null(Method(expDb1, "Close").Failure);

        DatabaseObject expDb2 = As<DatabaseObject>(Method(engExp, "OpenDatabase", expPath, false, false));
        AssertNotModelled(Method(expDb2, "OpenRecordset", "SELECT @@IDENTITY", 4), "NotModelled.IdentityAfterExplicitAutoNumberAddNew");
        Assert.Null(Method(expDb2, "Close").Failure);
    }

    [Fact]
    public void R77_dao_complex_attachment_mvf_appendonly_delete_and_compact_full_replay()
    {
        // Replays calls 17-111 of evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1).
        (DBEngineObject eng, _, _) = CreateEngine();
        string att1Path = Path.Combine(_dir, "q77-att1.txt");
        string att2Path = Path.Combine(_dir, "q77-att2.txt");
        File.WriteAllBytes(att1Path, "hello"u8.ToArray());
        File.WriteAllBytes(att2Path, "world2"u8.ToArray());

        string srcPath = Path.Combine(_dir, "q77-q4-cx.accdb");
        string compactPath = Path.Combine(_dir, "q77-q4-cx-compact.accdb");

        DatabaseObject dcx = As<DatabaseObject>(Method(eng, "CreateDatabase", srcPath, DbLangGeneral, DbVersion120));
        Assert.Null(Method(dcx, "Execute", "CREATE TABLE TCx (Id COUNTER CONSTRAINT PK_TCx PRIMARY KEY, Title TEXT(20))", DbFailOnError).Failure);

        DefinitionCollection tds = As<DefinitionCollection>(Get(dcx, "TableDefs"));
        TableDefObject td = As<TableDefObject>(Get(tds, "Item", "TCx"));
        DefinitionCollection flds = As<DefinitionCollection>(Get(td, "Fields"));

        NewFieldObject fatt = As<NewFieldObject>(Method(td, "CreateField", "Att", 101));
        Assert.Null(Method(flds, "Append", fatt).Failure);
        NewFieldObject ftag = As<NewFieldObject>(Method(td, "CreateField", "Tags", 109));
        Assert.Null(Method(flds, "Append", ftag).Failure);
        NewFieldObject fnot = As<NewFieldObject>(Method(td, "CreateField", "Notes", 12));
        Assert.Null(Method(flds, "Append", fnot).Failure);
        Assert.Null(Put(fnot, "AppendOnly", true).Failure);

        Assert.Null(Method(dcx, "Execute", "INSERT INTO TCx (Title, Notes) VALUES ('p1', 'v1')", DbFailOnError).Failure);
        Assert.Null(Method(dcx, "Execute", "INSERT INTO TCx (Title, Notes) VALUES ('p2', 'n2a')", DbFailOnError).Failure);
        Assert.Null(Method(dcx, "Execute", "INSERT INTO TCx (Title, Notes) VALUES ('p3_del', 'n3')", DbFailOnError).Failure);
        Assert.Null(Method(dcx, "Execute", "UPDATE TCx SET Notes = 'v2' WHERE Title = 'p1'", DbFailOnError).Failure);
        Assert.Null(Method(dcx, "Execute", "UPDATE TCx SET Notes = 'v3' WHERE Title = 'p1'", DbFailOnError).Failure);

        // Attach q77-att1.txt and Tags=('alpha','beta') on p1.
        DispatchObject rs1 = As<DispatchObject>(Method(dcx, "OpenRecordset", "SELECT * FROM TCx WHERE Title = 'p1'", 2));
        Assert.Null(Method(rs1, "Edit").Failure);
        DispatchObject rs1f = As<DispatchObject>(Get(rs1, "Fields"));
        DispatchObject fa = As<DispatchObject>(Get(rs1f, "Item", "Att"));
        DispatchObject ca = As<DispatchObject>(Get(fa, "Value"));
        DispatchObject caf = As<DispatchObject>(Get(ca, "Fields"));
        DispatchObject cafd = As<DispatchObject>(Get(caf, "Item", "FileData"));
        Assert.Null(Method(ca, "AddNew").Failure);
        Assert.Null(Method(cafd, "LoadFromFile", att1Path).Failure);
        Assert.Null(Method(ca, "Update").Failure);
        Assert.Null(Method(ca, "Close").Failure);

        DispatchObject ft = As<DispatchObject>(Get(rs1f, "Item", "Tags"));
        DispatchObject ct = As<DispatchObject>(Get(ft, "Value"));
        DispatchObject ctf = As<DispatchObject>(Get(ct, "Fields"));
        DispatchObject ctv = As<DispatchObject>(Get(ctf, "Item", "Value"));
        Assert.Null(Method(ct, "AddNew").Failure);
        Assert.Null(Put(ctv, "Value", "alpha").Failure);
        Assert.Null(Method(ct, "Update").Failure);
        Assert.Null(Method(ct, "AddNew").Failure);
        Assert.Null(Put(ctv, "Value", "beta").Failure);
        Assert.Null(Method(ct, "Update").Failure);
        Assert.Null(Method(ct, "Close").Failure);
        Assert.Null(Method(rs1, "Update").Failure);
        Assert.Null(Method(rs1, "Close").Failure);

        // Attach q77-att2.txt on p2.
        DispatchObject rs2 = As<DispatchObject>(Method(dcx, "OpenRecordset", "SELECT * FROM TCx WHERE Title = 'p2'", 2));
        Assert.Null(Method(rs2, "Edit").Failure);
        DispatchObject rs2f = As<DispatchObject>(Get(rs2, "Fields"));
        DispatchObject fa2 = As<DispatchObject>(Get(rs2f, "Item", "Att"));
        DispatchObject ca2 = As<DispatchObject>(Get(fa2, "Value"));
        DispatchObject caf2 = As<DispatchObject>(Get(ca2, "Fields"));
        DispatchObject cafd2 = As<DispatchObject>(Get(caf2, "Item", "FileData"));
        Assert.Null(Method(ca2, "AddNew").Failure);
        Assert.Null(Method(cafd2, "LoadFromFile", att2Path).Failure);
        Assert.Null(Method(ca2, "Update").Failure);
        Assert.Null(Method(ca2, "Close").Failure);
        Assert.Null(Method(rs2, "Update").Failure);
        Assert.Null(Method(rs2, "Close").Failure);

        // Call 93: DELETE p3_del, Close, CompactDatabase, verify call 107 SELECT.
        Assert.Null(Method(dcx, "Execute", "DELETE FROM TCx WHERE Title = 'p3_del'", DbFailOnError).Failure);
        Assert.Null(Method(dcx, "Close").Failure);

        Assert.Null(Method(eng, "CompactDatabase", srcPath, compactPath).Failure);

        DatabaseObject dcxr = As<DatabaseObject>(Method(eng, "OpenDatabase", compactPath, false, true));
        SelectRecordsetObject rcxr = As<SelectRecordsetObject>(Method(
            dcxr,
            "OpenRecordset",
            "SELECT Id, Title, Att.FileName AS FName, Tags.Value AS TagVal, Notes FROM TCx ORDER BY Id, Att.FileName, Tags.Value",
            4));
        DispatchObject rf = As<DispatchObject>(Get(rcxr, "Fields"));
        DispatchObject fId = As<DispatchObject>(Get(rf, "Item", 0));
        DispatchObject fTitle = As<DispatchObject>(Get(rf, "Item", 1));
        DispatchObject fName = As<DispatchObject>(Get(rf, "Item", 2));
        DispatchObject fTag = As<DispatchObject>(Get(rf, "Item", 3));
        DispatchObject fNotes = As<DispatchObject>(Get(rf, "Item", 4));

        var rows = new List<(int Id, string Title, string FName, string? TagVal, string Notes)>();
        while (!BoolOf(Get(rcxr, "EOF")))
        {
            CallResult tagCell = Get(fTag, "Value");
            Assert.Null(tagCell.Failure);
            NativeVariant tv = tagCell.HasScalar ? tagCell.Scalar : *tagCell.Value!.Pointer;
            string? tagText = tv.Type == VarType.Null ? null : Marshal.PtrToStringBSTR(tv.Pointer);
            tagCell.ReleaseUntaken();
            rows.Add((IntOf(Get(fId, "Value")), TextOf(Get(fTitle, "Value")), TextOf(Get(fName, "Value")), tagText, TextOf(Get(fNotes, "Value"))));
            Assert.Null(Method(rcxr, "MoveNext").Failure);
        }

        Assert.Equal(
        [
            (1, "p1", "q77-att1.txt", "alpha", "v3"),
            (1, "p1", "q77-att1.txt", "beta", "v3"),
            (2, "p2", "q77-att2.txt", null, "n2a"),
        ], rows);

        Assert.Null(Method(rcxr, "Close").Failure);
        Assert.Null(Method(dcxr, "Close").Failure);
    }
}
