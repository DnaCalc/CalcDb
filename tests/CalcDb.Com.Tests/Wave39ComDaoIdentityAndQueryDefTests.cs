using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 39 COM DAO parity tests for:
/// <list type="bullet">
/// <item>DAO <c>SELECT @@IDENTITY</c> and <c>SELECT @@IDENTITY AS Alias</c> via <c>Database.OpenRecordset</c>
/// (<c>r-fix-fmt-sort/fmt2b-au-explicit-high-ladder</c>, <c>fmt2b-au-reseed-ladder</c>,
/// <c>r-q-fmt-sort/auto-cancel-fail-accdb</c>, <c>auto-compact-accdb</c>,
/// <c>r-q31-sql-check-2/autonum-viol-dao-nofail-identity</c>,
/// <c>r-fix-cat-txn/write-alloc-counter-rollback-readid</c>,
/// <c>r-q55-cat-pct/ddl-alter-col-counter-accdb</c>).</item>
/// <item>DAO <c>QueryDef.CreateProperty</c> and <c>QueryDef.Properties</c> <c>Append</c>/<c>Value</c>/<c>Delete</c>
/// persistence and inherited-property guards (<c>r-cat-1/create-accdb-queries</c> #86-93,
/// <c>r-dao-1b/querydef-properties-enumerated</c>).</item>
/// <item>Unowned open gaps cleanly refused: <c>r-cat-1/field-rules</c> #31 (<c>NoSuchFunction()</c>),
/// <c>r-def-cursor-dao/mdb-pos-table</c> #117 (<c>PercentPosition</c> after <c>Delete</c>),
/// and crosstab <c>QueryDef.Fields</c> / <c>OpenRecordset("TRANSFORM ...")</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave39ComDaoIdentityAndQueryDefTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w39-com-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly EngineState _engine = new(new HostBinding(0xDA0_0390, Standalone: true, 0, 0, 0, 0, 0));

    private readonly List<WorkspaceObject> _openWorkspaces = [];

    public void Dispose()
    {
        for (int i = _openWorkspaces.Count - 1; i >= 0; i--)
        {
            while (_openWorkspaces[i].Transactions.Depth > 0)
            {
                _ = Method(_openWorkspaces[i], "Rollback");
            }
        }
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
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private DBEngineObject CreateEngine()
    {
        nint engine;
        Assert.Equal(0, DBEngineObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &engine));
        _held.Add(engine);
        return ComObject.Recover<DBEngineObject>(engine);
    }

    private CalcDb.Com.Ado.ConnectionObject CreateConnection()
    {
        nint conn;
        Assert.Equal(0, CalcDb.Com.Ado.ConnectionObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &conn));
        _held.Add(conn);
        CalcDb.Com.Ado.ConnectionObject obj = ComObject.Recover<CalcDb.Com.Ado.ConnectionObject>(conn);
        _ptrs[obj] = conn;
        return obj;
    }

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case int i: v->Vt = (ushort)VarType.I4; v->Int64 = (uint)i; break;
            case bool b: v->Vt = (ushort)VarType.Bool; v->Int64 = b ? 0xFFFF : 0; break;
            case string text: v->Vt = (ushort)VarType.Bstr; v->Pointer = Marshal.StringToBSTR(text); break;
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

    private static string TextOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        nint ptr = r.HasScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        string s = Marshal.PtrToStringBSTR(ptr);
        r.ReleaseUntaken();
        return s;
    }

    private static int IntOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        int v = (int)(r.HasScalar ? r.Scalar.Int64 : r.Value!.Pointer->Int64);
        r.ReleaseUntaken();
        return v;
    }

    private static bool BoolOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        bool v = (r.HasScalar ? r.Scalar.Int64 : r.Value!.Pointer->Int64) != 0;
        r.ReleaseUntaken();
        return v;
    }

    private static void AssertDaoError(CallResult r, int expectedNumber, string expectedSource, bool expectedErrorInfo = false)
    {
        Assert.NotNull(r.Failure);
        Assert.Equal(FailureKind.Dao, r.Failure!.Kind);
        Assert.Equal(expectedNumber, r.Failure.Number);
        Assert.Equal(expectedSource, r.Failure.Source);
        Assert.Equal(expectedErrorInfo, r.Failure.PublishesErrorInfo);
    }

    private static void AssertNotModelled(CallResult r, string predicate)
    {
        Assert.NotNull(r.Failure);
        Assert.Equal(FailureKind.NotModelled, r.Failure!.Kind);
        Assert.Contains(predicate, r.Failure.Description, StringComparison.Ordinal);
    }

    private int ReadDaoIdentity(DatabaseObject db, string sql = "SELECT @@IDENTITY", string? expectedAlias = null)
    {
        IdentityRecordsetObject rs = As<IdentityRecordsetObject>(Method(db, "OpenRecordset", sql, 4));
        Assert.False(BoolOf(Get(rs, "EOF")));

        IdentityFieldsObject flds = As<IdentityFieldsObject>(Get(rs, "Fields"));
        Assert.True(ReferenceEquals(flds, As<IdentityFieldsObject>(Get(rs, "Fields"))));
        Assert.Equal(1, IntOf(Get(flds, "Count")));
        IdentityFieldObject fld = As<IdentityFieldObject>(Get(flds, "Item", 0));
        Assert.True(ReferenceEquals(fld, As<IdentityFieldObject>(Get(flds, "Item", 0))));
        // evidence/r-q83-ready-gate/select-identity-dao-and-ado-accdb (30b822f478.a1 calls 14[0].0, 14[0].2, 20[0].2):
        // unaliased DAO SELECT @@IDENTITY reports Name = "Expr1000"; both unaliased and aliased report Size = 4.
        Assert.Equal(expectedAlias ?? "Expr1000", TextOf(Get(fld, "Name")));
        Assert.Equal(4, IntOf(Get(fld, "Type")));
        Assert.Equal(4, IntOf(Get(fld, "Size")));
        AssertNotModelled(Get(fld, "Attributes"), "NotModelled.IdentityFieldMember");
        AssertNotModelled(Get(rs, "BOF"), "NotModelled.IdentityRecordsetMember");
        int val = IntOf(Get(fld, "Value"));

        Assert.Null(Method(rs, "MoveNext").Failure);
        Assert.True(BoolOf(Get(rs, "EOF")));
        AssertNotModelled(Get(fld, "Value"), "NotModelled.IdentityFieldAtEof");

        Assert.Null(Method(rs, "Close").Failure);
        AssertNotModelled(Get(fld, "Value"), "NotModelled.IdentityFieldClosed");
        AssertDaoError(Get(rs, "EOF"), 3420, "DAO.Recordset");
        return val;
    }

    [Fact]
    public void Dao_SelectIdentity_Tracks_Execute_AddNew_NoFail_And_Preserves_Across_Failures_And_Rollback()
    {
        // Covers r-fix-fmt-sort/fmt2b-au-reseed-ladder, r-q-fmt-sort/auto-cancel-fail-accdb,
        // r-q31-sql-check-2/autonum-viol-dao-nofail-identity, r-fix-cat-txn/write-alloc-counter-rollback-readid.
        DBEngineObject engine = CreateEngine();
        string path = Path.Combine(_dir, "dao-identity.accdb");
        DatabaseObject db = As<DatabaseObject>(Method(engine, "CreateDatabase", path, DbLangGeneral, DbVersion120));

        // Initial value before any AutoNumber insert is 0.
        Assert.Equal(0, ReadDaoIdentity(db));

        Assert.Null(Method(db, "Execute", "CREATE TABLE Au (ID COUNTER CONSTRAINT PK_Au PRIMARY KEY, U LONG, S TEXT(20))", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "CREATE UNIQUE INDEX UX_U ON Au (U)", DbFailOnError).Failure);

        // Plain SQL INSERT updates @@IDENTITY; read with AS Ident alias.
        Assert.Null(Method(db, "Execute", "INSERT INTO Au (U, S) VALUES (1, 'one')", DbFailOnError).Failure);
        Assert.Equal(1, ReadDaoIdentity(db, "SELECT @@IDENTITY AS Ident", "Ident"));

        // AddNew + CancelUpdate does NOT advance @@IDENTITY.
        RecordsetObject rs = As<RecordsetObject>(Method(db, "OpenRecordset", "Au", 2));
        Assert.Null(Method(rs, "AddNew").Failure);
        FieldsObject rsFlds = As<FieldsObject>(Get(rs, "Fields"));
        FieldObject uFld = As<FieldObject>(Get(rsFlds, "Item", "U"));
        Assert.Null(Put(uFld, "Value", 100).Failure);
        Assert.Null(Method(rs, "CancelUpdate").Failure);
        Assert.Equal(1, ReadDaoIdentity(db));

        // Subsequent SQL INSERT reflects the ticket consumed during AddNew (3) and updates @@IDENTITY.
        Assert.Null(Method(db, "Execute", "INSERT INTO Au (U, S) VALUES (200, 'a')", DbFailOnError).Failure);
        Assert.Equal(3, ReadDaoIdentity(db));

        // Failed 3022 INSERT preserves prior @@IDENTITY (3).
        AssertDaoError(Method(db, "Execute", "INSERT INTO Au (U, S) VALUES (1, 'dup')", DbFailOnError), 3022, "DAO.Database");
        Assert.Equal(3, ReadDaoIdentity(db));

        // Recordset AddNew + Update updates @@IDENTITY (3022 consumed ticket 4, so AddNew gets 5), and Rollback preserves it.
        WorkspacesObject wss = As<WorkspacesObject>(Get(engine, "Workspaces"));
        WorkspaceObject ws = As<WorkspaceObject>(Get(wss, "Item", 0));
        _openWorkspaces.Add(ws);
        Assert.Null(Method(ws, "BeginTrans").Failure);
        Assert.Null(Method(rs, "AddNew").Failure);
        Assert.Null(Put(uFld, "Value", 300).Failure);
        Assert.Null(Method(rs, "Update").Failure);
        Assert.Equal(5, ReadDaoIdentity(db));
        Assert.Null(Method(ws, "Rollback").Failure);
        Assert.Equal(5, ReadDaoIdentity(db));

        // Table-type OpenRecordset("SELECT @@IDENTITY", 1) keeps 3011 refusal; unrecorded non-snapshot types refuse by name.
        AssertDaoError(Method(db, "OpenRecordset", "SELECT @@IDENTITY", 1), 3011, "DAO.Database");
        AssertNotModelled(Method(db, "OpenRecordset", "SELECT @@IDENTITY", 2), "NotModelled.IdentityRecordsetType");
        AssertNotModelled(Method(db, "OpenRecordset", "SELECT @@IDENTITY"), "NotModelled.IdentityRecordsetType");
        AssertNotModelled(Method(db, "OpenRecordset", "SELECT @@IDENTITY AS [Ident]", 4), "NotModelled.ParameterMarker");

        // Explicit AutoNumber assignment during Recordset.AddNew marks @@IDENTITY as unrecorded until a generated insert.
        Assert.Null(Method(rs, "AddNew").Failure);
        FieldObject idFld = As<FieldObject>(Get(rsFlds, "Item", "ID"));
        Assert.Null(Put(idFld, "Value", 50).Failure);
        Assert.Null(Put(uFld, "Value", 350).Failure);
        Assert.Null(Method(rs, "Update").Failure);
        AssertNotModelled(Method(db, "OpenRecordset", "SELECT @@IDENTITY", 4), "NotModelled.IdentityAfterExplicitAutoNumberAddNew");
        Assert.Null(Method(db, "Execute", "INSERT INTO Au (U, S) VALUES (360, 'gen-again')", DbFailOnError).Failure);
        Assert.Equal(51, ReadDaoIdentity(db));

        Assert.Null(Method(rs, "Close").Failure);
        Assert.Null(Method(db, "Close").Failure);

        // Reopening the same ACCDB file read/write on the same DBEngine/default Workspace persists @@IDENTITY (51)
        // (evidence/r-q55-cat-pct/ddl-alter-col-counter-accdb r-q55-cat-pct-ddl-alter-col-counter-accdb-v2.a1 calls 6-42;
        //  evidence/r-q76-lab-ready-gate/union-null-param-and-insert-note-coercion b14a7ad016.a1 calls 23-100).
        DatabaseObject dbReopen = As<DatabaseObject>(Method(engine, "OpenDatabase", path, false, false));
        Assert.Equal(51, ReadDaoIdentity(dbReopen));
        Assert.Null(Method(dbReopen, "Close").Failure);

        // A fresh DBEngine starts at 0 (evidence/r-q83-ready-gate/select-identity-dao-and-ado-accdb 30b822f478.a1 calls 12-23).
        nint freshEnginePtr;
        Assert.Equal(0, DBEngineObject.Create(new HostBinding(0xDA0_0390_0001, Standalone: true, 0, 0, 0, 0, 0), 0, NativeRoute.IidIDispatch, &freshEnginePtr));
        _held.Add(freshEnginePtr);
        DBEngineObject freshEngine = ComObject.Recover<DBEngineObject>(freshEnginePtr);
        DatabaseObject dbFresh = As<DatabaseObject>(Method(freshEngine, "OpenDatabase", path, false, false));
        Assert.Equal(0, ReadDaoIdentity(dbFresh));
        Assert.Null(Method(dbFresh, "Close").Failure);

        // Multi-row FROM-clause @@IDENTITY expression refuses by name (r-def-expr-sql/expr-nonjet-function-names #546 records single-row One only).
        DatabaseObject dbRead = As<DatabaseObject>(Method(engine, "OpenDatabase", path, false, true));
        AssertNotModelled(Method(dbRead, "OpenRecordset", "SELECT @@IDENTITY AS v FROM Au", 4), "NotModelled.IdentityFromRowCount");
        Assert.Null(Method(dbRead, "Close").Failure);
    }

    [Fact]
    public void Dao_SelectIdentity_Nofail_Check_Violation_Exposes_Consumed_Identity()
    {
        // r-q31-sql-check-2/autonum-viol-dao-nofail-identity
        DBEngineObject engine = CreateEngine();
        string path = Path.Combine(_dir, "dao-identity-nofail-check.accdb");
        DatabaseObject dbSetup = As<DatabaseObject>(Method(engine, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        Assert.Null(Method(dbSetup, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, V LONG)", DbFailOnError).Failure);
        Assert.Null(Method(dbSetup, "Close").Failure);

        CalcDb.Com.Ado.ConnectionObject cn = CreateConnection();
        Assert.Null(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0").Failure);
        Assert.Null(Put(cn, "Mode", 3).Failure);
        Assert.Null(Method(cn, "Open", $"Data Source={path}", "", "", -1).Failure);
        Assert.Null(Method(cn, "Execute", "ALTER TABLE T ADD CONSTRAINT CK_V CHECK (V >= 0)", null, 1).Failure);
        Assert.Null(Method(cn, "Close").Failure);

        DatabaseObject db = As<DatabaseObject>(Method(engine, "OpenDatabase", path, false, false));
        Assert.Null(Method(db, "Execute", "INSERT INTO T (V) VALUES (-1)", 0).Failure);
        Assert.Equal(0, IntOf(Get(db, "RecordsAffected")));
        Assert.Equal(1, ReadDaoIdentity(db, "SELECT @@IDENTITY AS Ident", "Ident"));
        Assert.Null(Method(db, "Close").Failure);
    }

    [Fact]
    public void Dao_QueryDef_CreateProperty_And_Properties_Append_Update_Delete_Persist_Across_Reopen()
    {
        // r-cat-1/create-accdb-queries #86-93 and r-dao-1b/querydef-properties-enumerated
        DBEngineObject engine = CreateEngine();
        string path = Path.Combine(_dir, "qd-props.accdb");
        DatabaseObject db = As<DatabaseObject>(Method(engine, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        Assert.Null(Method(db, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, A TEXT(20))", DbFailOnError).Failure);

        // Append an inherited user property on T so we verify inherited properties stay distinct from own properties.
        DefinitionCollection tds = As<DefinitionCollection>(Get(db, "TableDefs"));
        TableDefObject td = As<TableDefObject>(Get(tds, "Item", "T"));
        PropertyObject tDesc = As<PropertyObject>(Method(td, "CreateProperty", "TableProp", 10, "from table"));
        Assert.Null(Method(As<PropertiesObject>(Get(td, "Properties")), "Append", tDesc).Failure);

        // Create QueryDef and append Description via CreateProperty + Properties.Append (#86-89).
        QueryDefObject qprop = As<QueryDefObject>(Method(db, "CreateQueryDef", "QProp", "SELECT A FROM T;"));
        PropertyObject qpd = As<PropertyObject>(Method(qprop, "CreateProperty", "Description", 10, "query description"));
        PropertiesObject qpdc = As<PropertiesObject>(Get(qprop, "Properties"));
        Assert.Null(Method(qpdc, "Append", qpd).Failure);
        Assert.Equal("query description", TextOf(Get(qpd, "Value")));
        Assert.False(BoolOf(Get(qpd, "Inherited")));

        // QueryDef.CreateProperty error matrices mirror DAO validation (3001 / 3259 / NotModelled DDL).
        AssertDaoError(Method(qprop, "CreateProperty", new string('x', 65), 10, "a"), 3001, "DAO.QueryDef");
        AssertDaoError(Method(qprop, "CreateProperty", "BadType", 99, 1), 3259, "DAO.QueryDef");
        AssertNotModelled(Method(qprop, "CreateProperty", "DdlProp", 10, "x", true), "NotModelled.CreatePropertyDdl");

        // Detached temporary QueryDef still refuses Properties.Append cleanly.
        QueryDefObject qtemp = As<QueryDefObject>(Method(db, "CreateQueryDef", "", "SELECT A FROM T;"));
        PropertyObject qtempDraft = As<PropertyObject>(Method(qtemp, "CreateProperty", "TempProp", 10, "v"));
        AssertNotModelled(Method(As<PropertiesObject>(Get(qtemp, "Properties")), "Append", qtempDraft), "NotModelled.PropertiesAppend");
        Assert.Null(Method(db, "Close").Failure);

        // Reopen and verify persistence, inherited TableProp guard, update, and delete.
        db = As<DatabaseObject>(Method(engine, "OpenDatabase", path, false, false));
        DefinitionCollection qds = As<DefinitionCollection>(Get(db, "QueryDefs"));
        QueryDefObject q2 = As<QueryDefObject>(Get(qds, "Item", "QProp"));
        PropertiesObject ps2 = As<PropertiesObject>(Get(q2, "Properties"));
        PropertyObject d2 = As<PropertyObject>(Get(ps2, "Item", "Description"));
        Assert.Equal("query description", TextOf(Get(d2, "Value")));
        Assert.False(BoolOf(Get(d2, "Inherited")));

        PropertyObject inh = As<PropertyObject>(Get(ps2, "Item", "TableProp"));
        Assert.Equal("from table", TextOf(Get(inh, "Value")));
        Assert.True(BoolOf(Get(inh, "Inherited")));
        AssertNotModelled(Put(inh, "Value", "mutated"), "NotModelled.InheritedPropertyValuePut");
        AssertNotModelled(Method(ps2, "Delete", "TableProp"), "NotModelled.InheritedPropertyDelete");

        Assert.Null(Put(d2, "Value", "updated description").Failure);
        Assert.Null(Method(ps2, "Delete", "Description").Failure);
        AssertDaoError(Get(d2, "Value"), 3420, "DAO.Property");
        Assert.Null(Method(db, "Close").Failure);

        db = As<DatabaseObject>(Method(engine, "OpenDatabase", path, false, true));
        QueryDefObject q3 = As<QueryDefObject>(Get(As<DefinitionCollection>(Get(db, "QueryDefs")), "Item", "QProp"));
        AssertDaoError(Get(As<PropertiesObject>(Get(q3, "Properties")), "Item", "Description"), 3270, "DAO.Properties");
        Assert.Null(Method(db, "Close").Failure);
    }

    [Fact]
    public void Dao_Unowned_Crosstab_And_PostDelete_PercentPosition_Remain_Refused()
    {
        DBEngineObject engine = CreateEngine();
        string path = Path.Combine(_dir, "open-gaps.accdb");
        DatabaseObject db = As<DatabaseObject>(Method(engine, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        Assert.Null(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, A TEXT(20), B LONG)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO T VALUES (1, 'x', 10)", DbFailOnError).Failure);

        // TableCursor PercentPosition after Delete() remains unowned CalcDb.Isam NotObserved refusal.
        RecordsetObject rs = As<RecordsetObject>(Method(db, "OpenRecordset", "T", 1));
        Assert.Null(Method(rs, "MoveFirst").Failure);
        Assert.Null(Method(rs, "Delete").Failure);
        Assert.Equal(FailureKind.NotImplemented, Get(rs, "PercentPosition").Failure?.Kind);
        Assert.Null(Method(rs, "Close").Failure);

        // Crosstab QueryDef.Fields and OpenRecordset("TRANSFORM ...") now execute cleanly (Wave 41 Track A).
        // T is empty after the Delete() above, so dynamic crosstab exposes 1 row-heading field ("A") and EOF=True.
        QueryDefObject qx = As<QueryDefObject>(Method(db, "CreateQueryDef", "QX", "TRANSFORM Sum(B) AS SB SELECT A FROM T GROUP BY A PIVOT ID;"));
        DispatchObject qxFields = As<DispatchObject>(Get(qx, "Fields"));
        Assert.Equal(1, IntOf(Get(qxFields, "Count")));
        SelectRecordsetObject xrs = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "TRANSFORM Sum(B) AS SB SELECT A FROM T GROUP BY A PIVOT ID;", 4));
        Assert.True(BoolOf(Get(xrs, "EOF")));
        Assert.Null(Method(xrs, "Close").Failure);
        Assert.Null(Method(db, "Close").Failure);
    }
}
