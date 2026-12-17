using System.Runtime.InteropServices;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// COM/DAO and SQL end-to-end replay tests for Wave 42 Phase 2 (<c>r-q60-ready-gate</c>):
/// <list type="bullet">
/// <item>Jet 4 MDB 2-column SQL FK (<c>ddl-fk-2col-mdb</c>) and <c>EditFrame</c> orphan/partial-NULL 3201 vs all-NULL admit.</item>
/// <item><c>QueryDefs.Delete</c> inside depth-1 <c>BeginTrans</c> (<c>Rollback</c>/<c>CommitTrans</c>) and external LVAL <c>Expression</c> (<c>querydef-delete-shared-lvprop-accdb</c>).</item>
/// <item>DAO <c>Indexes.Append</c> flag combinations (<c>Primary+IgnoreNulls</c> clears <c>Primary</c>), <c>Memo</c> indexing, <c>OLE</c> 3409, and 3283/3264/3284/3058 (<c>dao-indexes-flags-and-nonindexable-accdb</c>).</item>
/// <item>ACCDB &amp; Jet 4 MDB draft setters (<c>Attributes=16</c>, <c>DefaultValue</c>, <c>Required</c>, <c>AllowZeroLength</c>, <c>ValidationRule</c>/<c>ValidationText</c>), user properties, and depth-1 <c>Fields.Append</c> (<c>dao-props-and-rich-tables-accdb-mdb</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave42R60ComTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion40 = 64;
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w42-r60-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly EngineState _engine = new(new HostBinding(0xDA0_060B, Standalone: true, 0, 0, 0, 0, 0));

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if ((VarType)v->Vt == VarType.Bstr)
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

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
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
        short v = unchecked((short)(r.HasScalar ? r.Scalar.Int64 : r.Value!.Pointer->Int64));
        r.ReleaseUntaken();
        return v != 0;
    }

    private string CreateFreshDb(DBEngineObject engine, string name, bool mdb)
    {
        string path = Path.Combine(_dir, name + (mdb ? ".mdb" : ".accdb"));
        DatabaseObject db = As<DatabaseObject>(Method(engine, "CreateDatabase", path, DbLangGeneral, mdb ? DbVersion40 : DbVersion120));
        Assert.Null(Method(db, "Close").Failure);
        return path;
    }

    [Fact]
    public void Jet4_mdb_two_column_fk_and_edit_frame_constraints()
    {
        // evidence/r-q60-ready-gate/ddl-fk-2col-mdb
        DBEngineObject engine = CreateEngine();
        string path = CreateFreshDb(engine, "fk-2col", mdb: true);

        DatabaseObject db = As<DatabaseObject>(Method(engine, "OpenDatabase", path, false, false));
        Assert.Null(Method(db, "Execute", "CREATE TABLE P (K1 LONG, K2 LONG, V TEXT(20), CONSTRAINT PK_P PRIMARY KEY (K1, K2))", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "CREATE TABLE C (ID LONG CONSTRAINT PK_C PRIMARY KEY, K1 LONG, K2 LONG, W TEXT(20))", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO P VALUES (1, 2, 'ok')", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "ALTER TABLE C ADD CONSTRAINT FK_C_P FOREIGN KEY (K1, K2) REFERENCES P (K1, K2)", DbFailOnError).Failure);

        DispatchObject rs = As<DispatchObject>(Method(db, "OpenRecordset", "C", 2));
        DispatchObject flds = As<DispatchObject>(Get(rs, "Fields"));

        // Orphan tuple (99, 99) -> 3201.
        Assert.Null(Method(rs, "AddNew").Failure);
        Assert.Null(Put(As<DispatchObject>(Get(flds, "Item", "ID")), "Value", 1).Failure);
        Assert.Null(Put(As<DispatchObject>(Get(flds, "Item", "K1")), "Value", 99).Failure);
        Assert.Null(Put(As<DispatchObject>(Get(flds, "Item", "K2")), "Value", 99).Failure);
        Assert.Equal(3201, Method(rs, "Update").Failure?.Number);
        Assert.Null(Method(rs, "CancelUpdate").Failure);

        // Partial NULL (1, NULL) -> 3201.
        Assert.Null(Method(rs, "AddNew").Failure);
        Assert.Null(Put(As<DispatchObject>(Get(flds, "Item", "ID")), "Value", 2).Failure);
        Assert.Null(Put(As<DispatchObject>(Get(flds, "Item", "K1")), "Value", 1).Failure);
        Assert.Null(Put(As<DispatchObject>(Get(flds, "Item", "K2")), "Value", DBNull.Value).Failure);
        Assert.Equal(3201, Method(rs, "Update").Failure?.Number);
        Assert.Null(Method(rs, "CancelUpdate").Failure);

        // Matching (1, 2) and all-NULL (NULL, NULL) both succeed.
        Assert.Null(Method(rs, "AddNew").Failure);
        Assert.Null(Put(As<DispatchObject>(Get(flds, "Item", "ID")), "Value", 3).Failure);
        Assert.Null(Put(As<DispatchObject>(Get(flds, "Item", "K1")), "Value", 1).Failure);
        Assert.Null(Put(As<DispatchObject>(Get(flds, "Item", "K2")), "Value", 2).Failure);
        Assert.Null(Method(rs, "Update").Failure);

        Assert.Null(Method(rs, "AddNew").Failure);
        Assert.Null(Put(As<DispatchObject>(Get(flds, "Item", "ID")), "Value", 4).Failure);
        Assert.Null(Put(As<DispatchObject>(Get(flds, "Item", "K1")), "Value", DBNull.Value).Failure);
        Assert.Null(Put(As<DispatchObject>(Get(flds, "Item", "K2")), "Value", DBNull.Value).Failure);
        Assert.Null(Method(rs, "Update").Failure);

        Assert.Null(Method(rs, "Close").Failure);
        Assert.Null(Method(db, "Close").Failure);

        DatabaseObject ro = As<DatabaseObject>(Method(engine, "OpenDatabase", path, false, true));
        DispatchObject rels = As<DispatchObject>(Get(ro, "Relations"));
        Assert.Equal(1, IntOf(Get(rels, "Count")));
        Assert.Equal("FK_C_P", TextOf(Get(As<DispatchObject>(Get(rels, "Item", 0)), "Name")));
        Assert.Null(Method(ro, "Close").Failure);
    }

    [Fact]
    public void QueryDefs_delete_in_transaction_rollback_commit_and_external_expression()
    {
        // evidence/r-q60-ready-gate/querydef-delete-shared-lvprop-accdb
        DBEngineObject engine = CreateEngine();
        string path = CreateFreshDb(engine, "qdef-del", mdb: false);

        string longExprSql = "SELECT ID FROM T WHERE "
            + string.Join(" OR ", Enumerable.Range(0, 12).Select(i => $"W = '{new string((char)('a' + i), 180)}'"));

        DatabaseObject db = As<DatabaseObject>(Method(engine, "OpenDatabase", path, false, false));
        Assert.Null(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, W TEXT(255))", DbFailOnError).Failure);
        Assert.Null(Method(db, "CreateQueryDef", "QTxn", "SELECT ID FROM T").Failure);
        Assert.Null(Method(db, "CreateQueryDef", "QExpr", longExprSql).Failure);
        Assert.Null(Method(db, "Close").Failure);

        byte[] beforeTxn = File.ReadAllBytes(path);
        db = As<DatabaseObject>(Method(engine, "OpenDatabase", path, false, false));
        DispatchObject qdfs = As<DispatchObject>(Get(db, "QueryDefs"));
        Assert.Equal(2, IntOf(Get(qdfs, "Count")));

        // Depth-1 BeginTrans Delete + Rollback restores QueryDefs and leaves file unchanged on Rollback.
        Assert.Null(Method(engine, "BeginTrans").Failure);
        Assert.Null(Method(qdfs, "Delete", "QTxn").Failure);
        Assert.Equal(1, IntOf(Get(qdfs, "Count")));
        Assert.Null(Method(engine, "Rollback").Failure);
        Assert.Null(Method(qdfs, "Refresh").Failure);
        Assert.Equal(2, IntOf(Get(qdfs, "Count")));
        Assert.Equal("SELECT ID\r\nFROM T;\r\n", TextOf(Get(As<DispatchObject>(Get(qdfs, "Item", "QTxn")), "SQL")));
        Assert.Equal(beforeTxn, ReadSharedBytes(path));

        // Nested BeginTrans (Depth > 1) stays cleanly refused as NotImplemented.
        Assert.Null(Method(engine, "BeginTrans").Failure);
        Assert.Null(Method(engine, "BeginTrans").Failure);
        Failure? nestedFail = Method(qdfs, "Delete", "QTxn").Failure;
        Assert.NotNull(nestedFail);
        Assert.Equal(FailureKind.NotImplemented, nestedFail.Kind);
        Assert.Null(Method(engine, "Rollback").Failure);
        Assert.Null(Method(engine, "Rollback").Failure);

        // Depth-1 BeginTrans Delete + CommitTrans commits permanently; external LVAL Expression deletes cleanly.
        Assert.Null(Method(engine, "BeginTrans").Failure);
        Assert.Null(Method(qdfs, "Delete", "QTxn").Failure);
        Assert.Null(Method(engine, "CommitTrans").Failure);
        Assert.Equal(1, IntOf(Get(qdfs, "Count")));
        Assert.Equal(3265, Get(qdfs, "Item", "QTxn").Failure?.Number);

        Assert.Null(Method(qdfs, "Delete", "QExpr").Failure);
        Assert.Equal(0, IntOf(Get(qdfs, "Count")));
        Assert.Null(Method(db, "Close").Failure);

        DatabaseObject ro = As<DatabaseObject>(Method(engine, "OpenDatabase", path, false, true));
        Assert.Equal(0, IntOf(Get(As<DispatchObject>(Get(ro, "QueryDefs")), "Count")));
        Assert.Null(Method(ro, "Close").Failure);
    }

    [Fact]
    public void Dao_indexes_flags_primary_ignorenulls_memo_and_ole_3409()
    {
        // evidence/r-q60-ready-gate/dao-indexes-flags-and-nonindexable-accdb
        DBEngineObject engine = CreateEngine();
        string path = CreateFreshDb(engine, "dao-idx", mdb: false);

        DatabaseObject db = As<DatabaseObject>(Method(engine, "OpenDatabase", path, false, false));
        Assert.Null(Method(db, "Execute", "CREATE TABLE TE (K TEXT(20), N LONG, M MEMO, O LONGBINARY)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "CREATE TABLE TP (K TEXT(20), N LONG)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO TP VALUES ('a', NULL)", DbFailOnError).Failure);

        DispatchObject tds = As<DispatchObject>(Get(db, "TableDefs"));
        DispatchObject te = As<DispatchObject>(Get(tds, "Item", "TE"));
        DispatchObject teIdxs = As<DispatchObject>(Get(te, "Indexes"));

        // Primary=-1, IgnoreNulls=-1 succeeds and silently clears Primary.
        DispatchObject ixPrimIgn = As<DispatchObject>(Method(te, "CreateIndex", "IX_PrimIgn"));
        Assert.Null(Put(ixPrimIgn, "Primary", true).Failure);
        Assert.Null(Put(ixPrimIgn, "IgnoreNulls", true).Failure);
        Assert.Null(Method(As<DispatchObject>(Get(ixPrimIgn, "Fields")), "Append", As<DispatchObject>(Method(ixPrimIgn, "CreateField", "K"))).Failure);
        Assert.Null(Method(teIdxs, "Append", ixPrimIgn).Failure);
        Assert.False(BoolOf(Get(ixPrimIgn, "Primary")));
        Assert.True(BoolOf(Get(ixPrimIgn, "IgnoreNulls")));

        // Zero fields -> 3264.
        DispatchObject ixZero = As<DispatchObject>(Method(te, "CreateIndex", "IX_Zero"));
        Assert.Equal(3264, Method(teIdxs, "Append", ixZero).Failure?.Number);

        // Duplicate index name -> 3284.
        DispatchObject ixDup = As<DispatchObject>(Method(te, "CreateIndex", "IX_PrimIgn"));
        Assert.Null(Method(As<DispatchObject>(Get(ixDup, "Fields")), "Append", As<DispatchObject>(Method(ixDup, "CreateField", "N"))).Failure);
        Assert.Equal(3284, Method(teIdxs, "Append", ixDup).Failure?.Number);

        // Unique+Required+IgnoreNulls -> succeeds.
        DispatchObject ixUri = As<DispatchObject>(Method(te, "CreateIndex", "IX_UniqReqIgn"));
        Assert.Null(Put(ixUri, "Unique", true).Failure);
        Assert.Null(Put(ixUri, "Required", true).Failure);
        Assert.Null(Put(ixUri, "IgnoreNulls", true).Failure);
        Assert.Null(Method(As<DispatchObject>(Get(ixUri, "Fields")), "Append", As<DispatchObject>(Method(ixUri, "CreateField", "N"))).Failure);
        Assert.Null(Method(teIdxs, "Append", ixUri).Failure);

        // Memo index via DAO -> succeeds.
        DispatchObject ixMemo = As<DispatchObject>(Method(te, "CreateIndex", "IX_DaoMemo"));
        Assert.Null(Method(As<DispatchObject>(Get(ixMemo, "Fields")), "Append", As<DispatchObject>(Method(ixMemo, "CreateField", "M"))).Failure);
        Assert.Null(Method(teIdxs, "Append", ixMemo).Failure);

        // OLE / LONGBINARY via DAO Indexes.Append and via SQL CREATE INDEX -> 3409.
        DispatchObject ixOle = As<DispatchObject>(Method(te, "CreateIndex", "IX_DaoOle"));
        Assert.Null(Method(As<DispatchObject>(Get(ixOle, "Fields")), "Append", As<DispatchObject>(Method(ixOle, "CreateField", "O"))).Failure);
        Assert.Equal(3409, Method(teIdxs, "Append", ixOle).Failure?.Number);
        Assert.Equal(3409, Method(db, "Execute", "CREATE INDEX IX_SqlOle ON TE (O)", DbFailOnError).Failure?.Number);

        // Primary on TP + Required=-1 on TP containing NULL -> 3058; second Primary -> 3283.
        DispatchObject tp = As<DispatchObject>(Get(tds, "Item", "TP"));
        DispatchObject tpIdxs = As<DispatchObject>(Get(tp, "Indexes"));
        DispatchObject tpPk = As<DispatchObject>(Method(tp, "CreateIndex", "IX_TP_PK"));
        Assert.Null(Put(tpPk, "Primary", true).Failure);
        Assert.Null(Method(As<DispatchObject>(Get(tpPk, "Fields")), "Append", As<DispatchObject>(Method(tpPk, "CreateField", "K"))).Failure);
        Assert.Null(Method(tpIdxs, "Append", tpPk).Failure);

        DispatchObject tpPk2 = As<DispatchObject>(Method(tp, "CreateIndex", "IX_TP_PK2"));
        Assert.Null(Put(tpPk2, "Primary", true).Failure);
        Assert.Null(Method(As<DispatchObject>(Get(tpPk2, "Fields")), "Append", As<DispatchObject>(Method(tpPk2, "CreateField", "N"))).Failure);
        Assert.Equal(3283, Method(tpIdxs, "Append", tpPk2).Failure?.Number);

        DispatchObject tpReq = As<DispatchObject>(Method(tp, "CreateIndex", "IX_TP_Req"));
        Assert.Null(Put(tpReq, "Required", true).Failure);
        Assert.Null(Method(As<DispatchObject>(Get(tpReq, "Fields")), "Append", As<DispatchObject>(Method(tpReq, "CreateField", "N"))).Failure);
        Assert.Equal(3058, Method(tpIdxs, "Append", tpReq).Failure?.Number);

        Assert.Null(Method(db, "Close").Failure);

        DatabaseObject ro = As<DatabaseObject>(Method(engine, "OpenDatabase", path, false, true));
        DispatchObject teRo = As<DispatchObject>(Get(As<DispatchObject>(Get(ro, "TableDefs")), "Item", "TE"));
        DispatchObject teRoIdxs = As<DispatchObject>(Get(teRo, "Indexes"));
        Assert.Equal(3, IntOf(Get(teRoIdxs, "Count")));
        Assert.NotNull(As<DispatchObject>(Get(teRoIdxs, "Item", "IX_DaoMemo")));
        Assert.Null(Method(ro, "Close").Failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dao_rich_tables_properties_draft_setters_and_txn_field_append(bool mdb)
    {
        // evidence/r-q60-ready-gate/dao-props-and-rich-tables-accdb-mdb
        DBEngineObject engine = CreateEngine();
        string path = CreateFreshDb(engine, mdb ? "rich-mdb" : "rich-accdb", mdb);

        DatabaseObject db = As<DatabaseObject>(Method(engine, "OpenDatabase", path, false, false));
        DispatchObject tds = As<DispatchObject>(Get(db, "TableDefs"));
        DispatchObject tp = As<DispatchObject>(Method(db, "CreateTableDef", "TP"));
        DispatchObject tpf = As<DispatchObject>(Get(tp, "Fields"));

        DispatchObject fId = As<DispatchObject>(Method(tp, "CreateField", "ID", 4));
        Assert.Null(Put(fId, "Attributes", 16).Failure);
        Assert.Null(Method(tpf, "Append", fId).Failure);

        DispatchObject fTxt = As<DispatchObject>(Method(tp, "CreateField", "TxtDef", 10, 20));
        Assert.Null(Put(fTxt, "DefaultValue", "\"abc\"").Failure);
        Assert.Null(Method(tpf, "Append", fTxt).Failure);

        DispatchObject fReq = As<DispatchObject>(Method(tp, "CreateField", "Req", 10, 10));
        Assert.Null(Put(fReq, "Required", true).Failure);
        Assert.Null(Put(fReq, "AllowZeroLength", true).Failure);
        Assert.Null(Method(tpf, "Append", fReq).Failure);

        DispatchObject fQty = As<DispatchObject>(Method(tp, "CreateField", "Qty", 4));
        Assert.Null(Put(fQty, "ValidationRule", "> 0").Failure);
        Assert.Null(Put(fQty, "ValidationText", "Qty must be positive").Failure);
        Assert.Null(Method(tpf, "Append", fQty).Failure);

        Assert.Null(Method(tds, "Append", tp).Failure);

        // Post-Append TableDef.Description, Field Caption/Format/InputMask/Description, Database user property.
        DispatchObject td = As<DispatchObject>(Get(tds, "Item", "TP"));
        DispatchObject tdProps = As<DispatchObject>(Get(td, "Properties"));
        Assert.Null(Method(tdProps, "Append", As<DispatchObject>(Method(td, "CreateProperty", "Description", 10, "TP desc"))).Failure);

        DispatchObject txtAttached = As<DispatchObject>(Get(As<DispatchObject>(Get(td, "Fields")), "Item", "TxtDef"));
        DispatchObject fldProps = As<DispatchObject>(Get(txtAttached, "Properties"));
        Assert.Null(Method(fldProps, "Append", As<DispatchObject>(Method(txtAttached, "CreateProperty", "Caption", 10, "Txt Caption"))).Failure);
        Assert.Null(Method(fldProps, "Append", As<DispatchObject>(Method(txtAttached, "CreateProperty", "Format", 10, "@"))).Failure);
        Assert.Null(Method(fldProps, "Append", As<DispatchObject>(Method(txtAttached, "CreateProperty", "InputMask", 10, "LLL"))).Failure);

        DispatchObject dbProps = As<DispatchObject>(Get(db, "Properties"));
        Assert.Null(Method(dbProps, "Append", As<DispatchObject>(Method(db, "CreateProperty", "CalcDbProbe", 10, "ok"))).Failure);

        // Depth-1 BeginTrans TableDef.Fields.Append Rollback and CommitTrans.
        DispatchObject tdFlds = As<DispatchObject>(Get(td, "Fields"));
        Assert.Null(Method(engine, "BeginTrans").Failure);
        Assert.Null(Method(tdFlds, "Append", As<DispatchObject>(Method(td, "CreateField", "Cx", 4))).Failure);
        Assert.Equal(5, IntOf(Get(tdFlds, "Count")));
        Assert.Null(Method(engine, "Rollback").Failure);
        Assert.Null(Method(tdFlds, "Refresh").Failure);
        Assert.Equal(4, IntOf(Get(tdFlds, "Count")));

        Assert.Null(Method(engine, "BeginTrans").Failure);
        Assert.Null(Method(tdFlds, "Append", As<DispatchObject>(Method(td, "CreateField", "Cx2", 4))).Failure);
        Assert.Null(Method(engine, "CommitTrans").Failure);
        Assert.Null(Method(db, "Close").Failure);

        DatabaseObject ro = As<DatabaseObject>(Method(engine, "OpenDatabase", path, false, true));
        Assert.Equal("ok", TextOf(Get(As<DispatchObject>(Get(As<DispatchObject>(Get(ro, "Properties")), "Item", "CalcDbProbe")), "Value")));
        DispatchObject tdRo = As<DispatchObject>(Get(As<DispatchObject>(Get(ro, "TableDefs")), "Item", "TP"));
        Assert.Equal("TP desc", TextOf(Get(As<DispatchObject>(Get(As<DispatchObject>(Get(tdRo, "Properties")), "Item", "Description")), "Value")));
        DispatchObject tdRoFlds = As<DispatchObject>(Get(tdRo, "Fields"));
        Assert.Equal(5, IntOf(Get(tdRoFlds, "Count")));
        Assert.Equal(16, IntOf(Get(As<DispatchObject>(Get(tdRoFlds, "Item", "ID")), "Attributes")) & 16);
        DispatchObject roTxt = As<DispatchObject>(Get(tdRoFlds, "Item", "TxtDef"));
        Assert.Equal("Txt Caption", TextOf(Get(As<DispatchObject>(Get(As<DispatchObject>(Get(roTxt, "Properties")), "Item", "Caption")), "Value")));
        Assert.Equal("\"abc\"", TextOf(Get(roTxt, "DefaultValue")));
        DispatchObject roReq = As<DispatchObject>(Get(tdRoFlds, "Item", "Req"));
        Assert.True(BoolOf(Get(roReq, "Required")));
        Assert.True(BoolOf(Get(roReq, "AllowZeroLength")));
        DispatchObject roQty = As<DispatchObject>(Get(tdRoFlds, "Item", "Qty"));
        Assert.Equal("> 0", TextOf(Get(roQty, "ValidationRule")));
        Assert.Equal("Qty must be positive", TextOf(Get(roQty, "ValidationText")));
        Assert.Null(Method(ro, "Close").Failure);
    }

    private static byte[] ReadSharedBytes(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] data = new byte[fs.Length];
        fs.ReadExactly(data);
        return data;
    }
}
