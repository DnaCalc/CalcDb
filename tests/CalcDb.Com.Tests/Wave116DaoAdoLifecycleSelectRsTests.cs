using System.Runtime.InteropServices;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 116 Track 2 regression tests for <c>BUG-CRB-059</c> (DAO/ADO lifecycle, transactional collection rollback,
/// Document rename rebind, Relation invalidation, Decimal DefaultValue scale, qualified Sum multi-column 3783,
/// ADO multi-sink source retention, and dispinterface Advise IDispatch fallback) and <c>BUG-CRB-066</c>
/// (<c>SelectRecordsetObject</c> appended-row <c>Move</c>, empty-base <c>MovePrevious</c>/<c>_addedRowBof</c>,
/// and <c>SetAbsolutePosition</c> clone-family population sync).
/// </summary>
public sealed unsafe class Wave116DaoAdoLifecycleSelectRsTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;
    private const int DbOpenDynaset = 2;

    private static readonly Guid DiidConnectionEvents = new("00001400-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid DiidRecordsetEvents = new("00001266-0000-0010-8000-00AA006D2EA4");

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w116-t2-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly EngineState _engine = new(new HostBinding(0xDA0_1162, Standalone: true, 0, 0, 0, 0, 0));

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

    private static void Ok(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        r.ReleaseUntaken();
    }

    private static void FailsDao(CallResult r, int expectedNumber)
    {
        Assert.NotNull(r.Failure);
        Assert.Equal(FailureKind.Dao, r.Failure!.Kind);
        Assert.Equal(unchecked((int)0x800A0000) | expectedNumber, r.Failure.Scode);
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

    private string CreateFreshDb(DBEngineObject engine, string name)
    {
        string path = Path.Combine(_dir, name + ".accdb");
        DatabaseObject db = As<DatabaseObject>(Method(engine, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        Ok(Method(db, "Close"));
        return path;
    }

    private DatabaseObject OpenDb(WorkspaceObject ws, string path) =>
        As<DatabaseObject>(Method(ws, "OpenDatabase", path, false, false));

    private static List<string> ListNames(Wave116DaoAdoLifecycleSelectRsTests self, DispatchObject collection)
    {
        int count = IntOf(self.Get(collection, "Count"));
        List<string> names = new(count);
        for (int i = 0; i < count; i++)
        {
            DispatchObject item = self.As<DispatchObject>(self.Get(collection, "Item", i));
            names.Add(TextOf(self.Get(item, "Name")));
        }
        return names;
    }

    [Fact]
    public void Rollback_preserves_stale_collections_until_refresh_and_restores_query_order_across_nested_txn()
    {
        // BUG-CRB-059 (II-12 §§16, 20; R-TXN-1 TXN-NEST; evidence/r-q58-ready-gate/dao-delete-rel-and-tdef-in-txn-accdb
        // 981030efb0.a1 calls 54-58; evidence/r-q53-conv-abspos-subq-loc/dao-ddl-begintrans-accdb calls 140-152;
        // evidence/r-q60-ready-gate/querydef-delete-shared-lvprop-accdb 326c54db3d.a1 calls 35-59):
        // ACE leaves cached DAO collections stale across Rollback until explicit Refresh(); Rollback reverts
        // uncommitted _queryOrder snapshots (including across nested inner CommitTrans -> outer Rollback) so
        // explicit Refresh() restores the exact pre-transaction collection membership and QueryDefs order.
        DBEngineObject eng = CreateEngine();
        string path = CreateFreshDb(eng, "rollback-collections");
        WorkspaceObject ws = As<WorkspaceObject>(Get(As<DispatchObject>(Get(eng, "Workspaces")), "Item", 0));

        DatabaseObject seedDb = OpenDb(ws, path);
        Ok(Method(seedDb, "Execute", "CREATE TABLE Parent (PID LONG CONSTRAINT PK_P PRIMARY KEY, V LONG)", DbFailOnError));
        Ok(Method(seedDb, "Execute", "CREATE TABLE Child1 (CID LONG CONSTRAINT PK_C1 PRIMARY KEY, PID LONG)", DbFailOnError));
        Ok(Method(seedDb, "Execute", "CREATE TABLE Child2 (CID LONG CONSTRAINT PK_C2 PRIMARY KEY, PID LONG)", DbFailOnError));
        Ok(Method(seedDb, "Execute", "ALTER TABLE Child1 ADD CONSTRAINT RelKeep FOREIGN KEY (PID) REFERENCES Parent (PID)", DbFailOnError));
        _ = As<QueryDefObject>(Method(seedDb, "CreateQueryDef", "Q1", "SELECT PID FROM Parent"));
        _ = As<QueryDefObject>(Method(seedDb, "CreateQueryDef", "Q2", "SELECT PID FROM Parent"));
        _ = As<QueryDefObject>(Method(seedDb, "CreateQueryDef", "Q3", "SELECT PID FROM Parent"));
        Ok(Method(seedDb, "Close"));

        DatabaseObject db = OpenDb(ws, path);
        try
        {
            DispatchObject tdfs = As<DispatchObject>(Get(db, "TableDefs"));
            DispatchObject rels = As<DispatchObject>(Get(db, "Relations"));
            DispatchObject qdfs = As<DispatchObject>(Get(db, "QueryDefs"));

            int baseTdfCount = IntOf(Get(tdfs, "Count"));
            Assert.Equal(1, IntOf(Get(rels, "Count")));
            Assert.Equal(["Q1", "Q2", "Q3"], ListNames(this, qdfs));

            QueryDefObject heldQ1 = As<QueryDefObject>(Get(qdfs, "Item", "Q1"));
            RelationObject heldRelKeep = As<RelationObject>(Get(rels, "Item", "RelKeep"));

            Ok(Method(ws, "BeginTrans"));

            // Append a new TableDef in txn
            DispatchObject draftTd = As<DispatchObject>(Method(db, "CreateTableDef", "TRb"));
            DispatchObject draftFld = As<DispatchObject>(Method(draftTd, "CreateField", "ID", 4));
            Ok(Method(As<DispatchObject>(Get(draftTd, "Fields")), "Append", draftFld));
            Ok(Method(tdfs, "Append", draftTd));
            Assert.Equal(baseTdfCount + 1, IntOf(Get(tdfs, "Count")));

            // Append a new Relation on Child2 and delete RelKeep on Child1 in txn
            DispatchObject draftRel = As<DispatchObject>(Method(db, "CreateRelation", "RelRb", "Parent", "Child2", 0));
            DispatchObject relFld = As<DispatchObject>(Method(draftRel, "CreateField", "PID"));
            Ok(Put(relFld, "ForeignName", "PID"));
            Ok(Method(As<DispatchObject>(Get(draftRel, "Fields")), "Append", relFld));
            Ok(Method(rels, "Append", draftRel));
            // evidence/r-q98-ready-gate/excl-dao-relations-append-3368-rollback-kept-pages-accdb-mdb (73424e6a1c.a1 calls 34, 40-42):
            // Relations.Item returns the exact appended COM wrapper identity (NewRelationObject attached to persisted Relation).
            DispatchObject heldRelRb = As<DispatchObject>(Get(rels, "Item", "RelRb"));
            Assert.Same(draftRel, heldRelRb);
            Assert.Equal("RelRb", TextOf(Get(heldRelRb, "Name")));

            Ok(Method(rels, "Delete", "RelKeep"));
            FailsDao(Get(heldRelKeep, "Name"), 3420);

            // Delete Q1 in txn
            Ok(Method(qdfs, "Delete", "Q1"));
            FailsDao(Get(heldQ1, "Name"), 3420);
            Assert.Equal(["Q2", "Q3"], ListNames(this, qdfs));

            // Rollback leaves cached collections stale until explicit Refresh() (r-q58 calls 54-58),
            // and explicit Refresh() restores post-rollback membership and exact pre-txn _queryOrder.
            Ok(Method(ws, "Rollback"));
            Assert.Equal(baseTdfCount + 1, IntOf(Get(tdfs, "Count")));
            FailsDao(Get(heldQ1, "Name"), 3420);
            FailsDao(Get(heldRelKeep, "Name"), 3420);

            Ok(Method(tdfs, "Refresh"));
            Assert.Equal(baseTdfCount, IntOf(Get(tdfs, "Count")));
            FailsDao(Get(tdfs, "Item", "TRb"), 3265);

            Ok(Method(rels, "Refresh"));
            Assert.Equal(1, IntOf(Get(rels, "Count")));
            FailsDao(Get(rels, "Item", "RelRb"), 3265);
            FailsDao(Get(heldRelRb, "Name"), 3420);
            RelationObject freshRelKeep = As<RelationObject>(Get(rels, "Item", "RelKeep"));
            Assert.Equal("RelKeep", TextOf(Get(freshRelKeep, "Name")));

            Ok(Method(qdfs, "Refresh"));
            Assert.Equal(["Q1", "Q2", "Q3"], ListNames(this, qdfs));
            QueryDefObject freshQ1 = As<QueryDefObject>(Get(qdfs, "Item", "Q1"));
            Assert.Equal("Q1", TextOf(Get(freshQ1, "Name")));

            // Nested inner CommitTrans promotes _queryOrder snapshot; outer Rollback + Refresh() still restores exact order.
            Ok(Method(ws, "BeginTrans"));
            Ok(Method(qdfs, "Delete", "Q1"));
            Ok(Method(ws, "BeginTrans"));
            Ok(Method(ws, "CommitTrans"));
            Ok(Method(ws, "Rollback"));
            Ok(Method(qdfs, "Refresh"));
            Assert.Equal(["Q1", "Q2", "Q3"], ListNames(this, qdfs));

            // Nested inner CommitTrans followed by outermost CommitTrans persists Q1 and RelKeep deletions.
            Ok(Method(ws, "BeginTrans"));
            Ok(Method(qdfs, "Delete", "Q1"));
            Ok(Method(rels, "Delete", "RelKeep"));
            Ok(Method(ws, "BeginTrans"));
            Ok(Method(ws, "CommitTrans"));
            Ok(Method(ws, "CommitTrans"));

            Assert.Equal(["Q2", "Q3"], ListNames(this, qdfs));
            Assert.Equal(0, IntOf(Get(rels, "Count")));
            FailsDao(Get(freshRelKeep, "Name"), 3420);
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void Documents_refresh_rebinds_renamed_table_and_query_documents_and_reads_txn_overlay()
    {
        // BUG-CRB-059 (II-12 §§16, 20; R-DAO-1 DAO-META; evidence/r-q68-ready-gate/mdb-pos-create-pages-and-date-append-accdb):
        DBEngineObject eng = CreateEngine();
        string path = CreateFreshDb(eng, "doc-rebind-overlay");
        WorkspaceObject ws = As<WorkspaceObject>(Get(As<DispatchObject>(Get(eng, "Workspaces")), "Item", 0));
        DatabaseObject db = OpenDb(ws, path);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE TOrig (ID LONG)", DbFailOnError));
            _ = As<QueryDefObject>(Method(db, "CreateQueryDef", "QOrig", "SELECT ID FROM TOrig"));

            DispatchObject tablesContainer = As<DispatchObject>(Get(As<DispatchObject>(Get(db, "Containers")), "Item", "Tables"));
            DispatchObject docs = As<DispatchObject>(Get(tablesContainer, "Documents"));
            Ok(Method(docs, "Refresh"));

            DocumentObject docT = As<DocumentObject>(Get(docs, "Item", "TOrig"));
            DocumentObject docQ = As<DocumentObject>(Get(docs, "Item", "QOrig"));
            Assert.Equal("TOrig", TextOf(Get(docT, "Name")));
            Assert.Equal("QOrig", TextOf(Get(docQ, "Name")));

            // In-place rename of TableDef and QueryDef keeps Entry.Id; Documents.Refresh() rebinds instead of 3420.
            DispatchObject td = As<DispatchObject>(Get(As<DispatchObject>(Get(db, "TableDefs")), "Item", "TOrig"));
            Ok(Put(td, "Name", "TRenamed"));
            DispatchObject qd = As<DispatchObject>(Get(As<DispatchObject>(Get(db, "QueryDefs")), "Item", "QOrig"));
            Ok(Put(qd, "Name", "QRenamed"));

            Ok(Method(docs, "Refresh"));
            Assert.Equal("TRenamed", TextOf(Get(docT, "Name")));
            Assert.Equal("QRenamed", TextOf(Get(docQ, "Name")));
            Assert.Same(docT, As<DocumentObject>(Get(docs, "Item", "TRenamed")));
            Assert.Same(docQ, As<DocumentObject>(Get(docs, "Item", "QRenamed")));
            _ = As<DispatchObject>(Get(docT, "Properties"));
            _ = As<DispatchObject>(Get(docQ, "Properties"));

            // Subsequent DROP TABLE + Documents.Refresh() still invalidates the rebound Document to 3420.
            Ok(Method(db, "Execute", "DROP TABLE TRenamed", DbFailOnError));
            Assert.Equal("TRenamed", TextOf(Get(docT, "Name")));
            Ok(Method(docs, "Refresh"));
            FailsDao(Get(docT, "Name"), 3420);

            // Transaction overlay visibility in DocumentsMembership() / Documents.Refresh()
            Ok(Method(ws, "BeginTrans"));
            DispatchObject draftTd = As<DispatchObject>(Method(db, "CreateTableDef", "TTxnDoc"));
            DispatchObject draftFld = As<DispatchObject>(Method(draftTd, "CreateField", "ID", 4));
            Ok(Method(As<DispatchObject>(Get(draftTd, "Fields")), "Append", draftFld));
            Ok(Method(As<DispatchObject>(Get(db, "TableDefs")), "Append", draftTd));

            Ok(Method(docs, "Refresh"));
            DocumentObject docTxn = As<DocumentObject>(Get(docs, "Item", "TTxnDoc"));
            Assert.Equal("TTxnDoc", TextOf(Get(docTxn, "Name")));

            Ok(Method(ws, "Rollback"));
            Ok(Method(docs, "Refresh"));
            FailsDao(Get(docTxn, "Name"), 3420);
            FailsDao(Get(docs, "Item", "TTxnDoc"), 3265);
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void Relation_and_relation_field_invalidate_3420_on_relations_delete_and_drop_constraint_refresh()
    {
        // BUG-CRB-059 (II-12 §§16, 20; R-DAO-1 CAT-D):
        DBEngineObject eng = CreateEngine();
        string path = CreateFreshDb(eng, "rel-invalidate");
        WorkspaceObject ws = As<WorkspaceObject>(Get(As<DispatchObject>(Get(eng, "Workspaces")), "Item", 0));
        DatabaseObject db = OpenDb(ws, path);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE Parent (PID LONG CONSTRAINT PK_P PRIMARY KEY)", DbFailOnError));
            Ok(Method(db, "Execute", "CREATE TABLE Child1 (CID LONG CONSTRAINT PK_C1 PRIMARY KEY, P1 LONG)", DbFailOnError));
            Ok(Method(db, "Execute", "CREATE TABLE Child2 (CID LONG CONSTRAINT PK_C2 PRIMARY KEY, P2 LONG)", DbFailOnError));
            Ok(Method(db, "Execute", "ALTER TABLE Child1 ADD CONSTRAINT RelDao FOREIGN KEY (P1) REFERENCES Parent (PID)", DbFailOnError));
            Ok(Method(db, "Execute", "ALTER TABLE Child2 ADD CONSTRAINT RelSql FOREIGN KEY (P2) REFERENCES Parent (PID)", DbFailOnError));

            DispatchObject rels = As<DispatchObject>(Get(db, "Relations"));
            RelationObject relDao = As<RelationObject>(Get(rels, "Item", "RelDao"));
            DispatchObject relDaoFields = As<DispatchObject>(Get(relDao, "Fields"));
            RelationFieldObject relDaoFld0 = As<RelationFieldObject>(Get(relDaoFields, "Item", 0));
            DispatchObject relDaoProps = As<DispatchObject>(Get(relDao, "Properties"));

            // DAO Relations.Delete immediately invalidates Relation, Relation.Fields, RelationField, and Properties -> 3420.
            Ok(Method(rels, "Delete", "RelDao"));
            FailsDao(Get(relDao, "Name"), 3420);
            FailsDao(Get(relDao, "Table"), 3420);
            FailsDao(Get(relDao, "ForeignTable"), 3420);
            FailsDao(Get(relDao, "Attributes"), 3420);
            FailsDao(Get(relDaoFields, "Count"), 3420);
            FailsDao(Get(relDaoFld0, "Name"), 3420);
            FailsDao(Get(relDaoFld0, "ForeignName"), 3420);
            FailsDao(Get(relDaoProps, "Count"), 3420);

            // SQL DROP CONSTRAINT keeps held Relation readable until Relations.Refresh(), then invalidates -> 3420.
            RelationObject relSql = As<RelationObject>(Get(rels, "Item", "RelSql"));
            DispatchObject relSqlFields = As<DispatchObject>(Get(relSql, "Fields"));
            RelationFieldObject relSqlFld0 = As<RelationFieldObject>(Get(relSqlFields, "Item", 0));

            Ok(Method(db, "Execute", "ALTER TABLE Child2 DROP CONSTRAINT RelSql", DbFailOnError));
            Assert.Equal("RelSql", TextOf(Get(relSql, "Name")));
            Assert.Equal("PID", TextOf(Get(relSqlFld0, "Name")));

            Ok(Method(rels, "Refresh"));
            FailsDao(Get(relSql, "Name"), 3420);
            FailsDao(Get(relSqlFields, "Count"), 3420);
            FailsDao(Get(relSqlFld0, "Name"), 3420);
            FailsDao(Get(relSqlFld0, "ForeignName"), 3420);
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void FieldValidationRuleValidator_decimal_default_scale_and_table_qualified_sum_3783()
    {
        // BUG-CRB-059:
        // (1) ValidateDefaultValue restricts fractional scale truncation to draft DECIMAL(38, 0)
        //     (evidence/r-q66-ready-gate/value-diff-defaults-and-dup-create-sql-accdb 69b549cbae.a1 calls 59-61).
        // (2) CollectTableColumns resolves `[T].[V]` / `T.V` via FieldNameComparison so `> Sum([T].[V])` fails DAO 3783
        //     (evidence/r-q42-field-rule-and/put-refusals-accdb row 73).
        DBEngineObject eng = CreateEngine();
        string path = CreateFreshDb(eng, "valrule-decimal-sum");
        WorkspaceObject ws = As<WorkspaceObject>(Get(As<DispatchObject>(Get(eng, "Workspaces")), "Item", 0));
        // Create T via ADO ANSI-92 DDL so DECIMAL(10, 2) and DECIMAL(18, 0) columns are created natively.
        var adoBinding = new HostBinding(0xAD0_1163, Standalone: true, 0, 0, 0, 0, 0);
        nint cnPtr = 0;
        Assert.Equal(0, ConnectionObject.Create(adoBinding, 0, NativeRoute.IidIDispatch, &cnPtr));
        _held.Add(cnPtr);
        ConnectionObject cn = ComObject.Recover<ConnectionObject>(cnPtr);
        Ok(Method(cn, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={path};", "", "", -1));
        Ok(Method(cn, "Execute", "CREATE TABLE T (V LONG, W LONG, FDec10_2 DECIMAL(10, 2), FDec18_0 DECIMAL(18, 0))", null, 128));
        Ok(Method(cn, "Close"));

        DatabaseObject db = OpenDb(ws, path);
        try
        {
            DispatchObject tdDraft = As<DispatchObject>(Method(db, "CreateTableDef", "TDraft"));
            DispatchObject fDraftDec = As<DispatchObject>(Method(tdDraft, "CreateField", "FDecDraft", 20));
            Ok(Method(As<DispatchObject>(Get(tdDraft, "Fields")), "Append", fDraftDec));
            Ok(Method(As<DispatchObject>(Get(db, "TableDefs")), "Append", tdDraft));

            ExpressionContext defaultCtx = db.CreateExpressionContext(ExpressionUse.DefaultValue);
            ExpressionContext ruleCtx = db.CreateExpressionContext(ExpressionUse.ValidationRule);

            TableDefinition tDef = db.Definition(db.Catalog.LocalTables(db.Format).First(e => e.Name == "T"), out _)!;
            TableDefinition draftDef = db.Definition(db.Catalog.LocalTables(db.Format).First(e => e.Name == "TDraft"), out _)!;

            ColumnDescriptor draftDec38_0 = draftDef.Columns.First(c => c.Name == "FDecDraft");
            Assert.Equal(38, draftDec38_0.NumericPrecision);
            Assert.Equal(0, draftDec38_0.NumericScale);

            ColumnDescriptor dec10_2 = tDef.Columns.First(c => c.Name == "FDec10_2");
            ColumnDescriptor dec18_0 = tDef.Columns.First(c => c.Name == "FDec18_0");
            ColumnDescriptor colW = tDef.Columns.First(c => c.Name == "W");

            Assert.Null(FieldValidationRuleValidator.ValidateDefaultValue("TDraft", draftDec38_0, "12.34", defaultCtx));
            Assert.Null(FieldValidationRuleValidator.ValidateDefaultValue("T", dec10_2, "12.34", defaultCtx));
            Assert.Null(FieldValidationRuleValidator.ValidateDefaultValue("T", dec10_2, "12.340", defaultCtx));

            Failure? overScale10_2 = FieldValidationRuleValidator.ValidateDefaultValue("T", dec10_2, "12.345", defaultCtx);
            Assert.NotNull(overScale10_2);
            Assert.Equal(FailureKind.NotImplemented, overScale10_2!.Kind);

            Failure? overScale18_0 = FieldValidationRuleValidator.ValidateDefaultValue("T", dec18_0, "12.34", defaultCtx);
            Assert.NotNull(overScale18_0);
            Assert.Equal(FailureKind.NotImplemented, overScale18_0!.Kind);

            // Multi-column Sum with table-qualified `[T].[V]` and `t.v` -> DAO 3783 instead of NotModelled.Function.
            Failure? qualifiedBracket = FieldValidationRuleValidator.Validate("T", tDef, colW, "> Sum([T].[V])", ruleCtx);
            Assert.NotNull(qualifiedBracket);
            Assert.Equal(FailureKind.Dao, qualifiedBracket!.Kind);
            Assert.Equal(unchecked((int)0x800A0000) | 3783, qualifiedBracket.Scode);

            Failure? qualifiedBare = FieldValidationRuleValidator.Validate("T", tDef, colW, "> Sum(t.v)", ruleCtx);
            Assert.NotNull(qualifiedBare);
            Assert.Equal(FailureKind.Dao, qualifiedBare!.Kind);
            Assert.Equal(unchecked((int)0x800A0000) | 3783, qualifiedBare.Scode);

            Failure? wrongTable = FieldValidationRuleValidator.Validate("T", tDef, colW, "> Sum([Other].[V])", ruleCtx);
            Assert.NotNull(wrongTable);
            Assert.Equal(FailureKind.NotModelled, wrongTable!.Kind);
            Assert.StartsWith("NotModelled.Function:", wrongTable.Description, StringComparison.Ordinal);

            Failure? sameColQualified = FieldValidationRuleValidator.Validate("T", tDef, colW, "> Sum([T].[W])", ruleCtx);
            Assert.NotNull(sameColQualified);
            Assert.Equal(FailureKind.NotModelled, sameColQualified!.Kind);
            Assert.StartsWith("NotModelled.Function:", sameColQualified.Description, StringComparison.Ordinal);
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void AdoEvents_retains_source_objects_across_multisink_release_and_advise_falls_back_to_IDispatch()
    {
        // BUG-CRB-059 (II-13 §§11, 15; R-ADO-1 ADO-EVENT):
        // (1) Pure IDispatch-only sink (returns E_NOINTERFACE for DIID_ConnectionEvents / DIID_RecordsetEvents)
        //     connects via IDispatch fallback; IUnknown-only sink still fails CONNECT_E_CANNOTCONNECT.
        // (2) Synchronous multi-sink dispatch retains connection/recordset so Sink #1 releasing the last external
        //     COM reference cannot destroy the source before Sink #2 runs.
        DBEngineObject eng = CreateEngine();
        string path = CreateFreshDb(eng, "ado-events-lifetime");
        WorkspaceObject ws = As<WorkspaceObject>(Get(As<DispatchObject>(Get(eng, "Workspaces")), "Item", 0));
        DatabaseObject seedDb = OpenDb(ws, path);
        Ok(Method(seedDb, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY)", DbFailOnError));
        Ok(Method(seedDb, "Execute", "INSERT INTO T VALUES (1)", DbFailOnError));
        Ok(Method(seedDb, "Close"));

        var adoBinding = new HostBinding(0xAD0_1162, Standalone: true, 0, 0, 0, 0, 0);
        nint connRaw = 0;
        Assert.Equal(0, ConnectionObject.Create(adoBinding, 0, NativeRoute.IidIDispatch, &connRaw));
        nint[] connBox = [connRaw];
        ConnectionObject connObj = ComObject.Recover<ConnectionObject>(connRaw);

        nint rsRaw = 0;
        Assert.Equal(0, AdoRecordsetObject.Create(adoBinding, 0, NativeRoute.IidIDispatch, &rsRaw));
        nint[] rsBox = [rsRaw];
        AdoRecordsetObject rsObj = ComObject.Recover<AdoRecordsetObject>(rsRaw);

        bool connReleasedDuringSink1 = false;
        bool connSink2SawValidSource = false;
        bool rsReleasedDuringSink1 = false;
        bool rsSink2SawValidSource = false;

        using var unkOnlySink = new CustomQuerySink(acceptDiid: false, acceptDispatch: false, Guid.Empty);
        using var connDispatchOnlySink1 = new CustomQuerySink(acceptDiid: false, acceptDispatch: true, DiidConnectionEvents, (dispId, _) =>
        {
            if (dispId == AdoEvents.DispIdDisconnect && connBox[0] != 0)
            {
                Marshal.Release(connBox[0]);
                connBox[0] = 0;
                connReleasedDuringSink1 = true;
            }
        });
        using var connDispatchOnlySink2 = new CustomQuerySink(acceptDiid: false, acceptDispatch: true, DiidConnectionEvents, (dispId, args) =>
        {
            if (dispId == AdoEvents.DispIdDisconnect && args.Count == 2 && args[1] != 0)
            {
                // Verify the Connection pointer is still live (AddRef/Release + State property get succeed without UAF).
                int rc = Marshal.AddRef(args[1]);
                Marshal.Release(args[1]);
                connSink2SawValidSource = rc >= 2 && IntOf(Get(connObj, "State")) == 0;
            }
        });

        using var rsDispatchOnlySink1 = new CustomQuerySink(acceptDiid: false, acceptDispatch: true, DiidRecordsetEvents, (dispId, _) =>
        {
            if (dispId == AdoEvents.DispIdEndOfRecordset && rsBox[0] != 0)
            {
                Marshal.Release(rsBox[0]);
                rsBox[0] = 0;
                rsReleasedDuringSink1 = true;
            }
        });
        using var rsDispatchOnlySink2 = new CustomQuerySink(acceptDiid: false, acceptDispatch: true, DiidRecordsetEvents, (dispId, args) =>
        {
            if (dispId == AdoEvents.DispIdEndOfRecordset && args.Count == 3 && args[2] != 0)
            {
                int rc = Marshal.AddRef(args[2]);
                Marshal.Release(args[2]);
                rsSink2SawValidSource = rc >= 2 && BoolOf(Get(rsObj, "EOF"));
            }
        });

        try
        {
            // Advise IDispatch-only sinks to Connection (DIID_ConnectionEvents) and verify IUnknown-only refusal.
            Assert.Equal(0, NativeRoute.QueryInterface(connBox[0], ComIids.IConnectionPointContainer, out nint cpc));
            try
            {
                Guid iidConn = DiidConnectionEvents;
                nint cp = 0;
                Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, nint*, int>)NativeRoute.Vtable(cpc)[4])(cpc, &iidConn, &cp));
                try
                {
                    uint badCookie = 77;
                    Assert.Equal(HResults.CONNECT_E_CANNOTCONNECT, ((delegate* unmanaged<nint, nint, uint*, int>)NativeRoute.Vtable(cp)[5])(cp, unkOnlySink.Pointer, &badCookie));
                    Assert.Equal(0u, badCookie);

                    uint c1 = 0, c2 = 0;
                    Assert.Equal(0, ((delegate* unmanaged<nint, nint, uint*, int>)NativeRoute.Vtable(cp)[5])(cp, connDispatchOnlySink1.Pointer, &c1));
                    Assert.Equal(0, ((delegate* unmanaged<nint, nint, uint*, int>)NativeRoute.Vtable(cp)[5])(cp, connDispatchOnlySink2.Pointer, &c2));
                    Assert.True(c1 > 0 && c2 > c1);
                }
                finally
                {
                    Marshal.Release(cp);
                }
            }
            finally
            {
                Marshal.Release(cpc);
            }

            // Open and Close Connection -> Close fires Disconnect synchronously to both IDispatch-only sinks.
            // Sink #1 drops the last external COM ref; AdoEvents retains Connection so Sink #2 still runs safely.
            string connStr = $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={path};";
            Ok(Method(connObj, "Open", connStr, "", "", -1));
            Ok(Method(connObj, "Close"));
            Assert.True(connReleasedDuringSink1);
            Assert.True(connSink2SawValidSource);
            Assert.Equal(1, connDispatchOnlySink1.References);
            Assert.Equal(1, connDispatchOnlySink2.References);

            // Repeat for Recordset (DIID_RecordsetEvents): open a disconnected Recordset, advise IDispatch-only sinks,
            // move past EOF to fire EndOfRecordset where Sink #1 releases the last external ref.
            Ok(Method(As<DispatchObject>(Get(rsObj, "Fields")), "Append", "ID", 3));
            Ok(Method(rsObj, "Open"));
            Ok(Method(rsObj, "AddNew"));
            Ok(Put(As<DispatchObject>(Get(As<DispatchObject>(Get(rsObj, "Fields")), "Item", "ID")), "Value", 1));
            Ok(Method(rsObj, "Update"));

            Assert.Equal(0, NativeRoute.QueryInterface(rsBox[0], ComIids.IConnectionPointContainer, out nint rsCpc));
            try
            {
                Guid iidRs = DiidRecordsetEvents;
                nint rsCp = 0;
                Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, nint*, int>)NativeRoute.Vtable(rsCpc)[4])(rsCpc, &iidRs, &rsCp));
                try
                {
                    uint badCookie = 88;
                    Assert.Equal(HResults.CONNECT_E_CANNOTCONNECT, ((delegate* unmanaged<nint, nint, uint*, int>)NativeRoute.Vtable(rsCp)[5])(rsCp, unkOnlySink.Pointer, &badCookie));

                    uint r1 = 0, r2 = 0;
                    Assert.Equal(0, ((delegate* unmanaged<nint, nint, uint*, int>)NativeRoute.Vtable(rsCp)[5])(rsCp, rsDispatchOnlySink1.Pointer, &r1));
                    Assert.Equal(0, ((delegate* unmanaged<nint, nint, uint*, int>)NativeRoute.Vtable(rsCp)[5])(rsCp, rsDispatchOnlySink2.Pointer, &r2));
                    Assert.True(r1 > 0 && r2 > r1);
                }
                finally
                {
                    Marshal.Release(rsCp);
                }
            }
            finally
            {
                Marshal.Release(rsCpc);
            }

            // MoveNext onto EOF triggers EndOfRecordset; Sink #1 drops last external ref, Sink #2 still observes live Recordset.
            Ok(Method(rsObj, "MoveNext"));
            Assert.True(rsReleasedDuringSink1);
            Assert.True(rsSink2SawValidSource);
            Assert.Equal(1, rsDispatchOnlySink1.References);
            Assert.Equal(1, rsDispatchOnlySink2.References);
        }
        finally
        {
            if (connBox[0] != 0)
            {
                Marshal.Release(connBox[0]);
            }
            if (rsBox[0] != 0)
            {
                Marshal.Release(rsBox[0]);
            }
        }
    }

    [Fact]
    public void SelectRecordset_move_handles_appended_rows_forward_zero_and_backward()
    {
        // BUG-CRB-066 (R-CURSOR-1 CUR-POS/CUR-EDIT; II-07, II-12 §§10, 26):
        DBEngineObject eng = CreateEngine();
        string path = CreateFreshDb(eng, "selectrs-move-added");
        WorkspaceObject ws = As<WorkspaceObject>(Get(As<DispatchObject>(Get(eng, "Workspaces")), "Item", 0));
        DatabaseObject db = OpenDb(ws, path);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG)", DbFailOnError));
            Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 10)", DbFailOnError));
            Ok(Method(db, "Execute", "INSERT INTO T VALUES (2, 20)", DbFailOnError));

            SelectRecordsetObject rs = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT ID, V FROM T ORDER BY ID", DbOpenDynaset));
            try
            {
                DispatchObject flds = As<DispatchObject>(Get(rs, "Fields"));
                DispatchObject fId = As<DispatchObject>(Get(flds, "Item", "ID"));
                DispatchObject fV = As<DispatchObject>(Get(flds, "Item", "V"));

                Ok(Method(rs, "AddNew"));
                Ok(Put(fId, "Value", 3));
                Ok(Put(fV, "Value", 30));
                Ok(Method(rs, "Update"));

                Ok(Method(rs, "AddNew"));
                Ok(Put(fId, "Value", 4));
                Ok(Put(fV, "Value", 40));
                Ok(Method(rs, "Update"));

                // From base row 0 (ID=1), Move(2) lands on _addedRows[0] (ID=3) without skipping added rows.
                Assert.Equal(1, IntOf(Get(fId, "Value")));
                Ok(Method(rs, "Move", 2));
                Assert.Equal(3, IntOf(Get(fId, "Value")));
                Assert.False(BoolOf(Get(rs, "BOF")));
                Assert.False(BoolOf(Get(rs, "EOF")));

                // Move(0) on appended row stays on that appended row.
                Ok(Method(rs, "Move", 0));
                Assert.Equal(3, IntOf(Get(fId, "Value")));

                // MoveLast -> ID=4, then Move(0) stays on ID=4 (never fails 3021 or teleports to base row).
                Ok(Method(rs, "MoveLast"));
                Assert.Equal(4, IntOf(Get(fId, "Value")));
                Ok(Method(rs, "Move", 0));
                Assert.Equal(4, IntOf(Get(fId, "Value")));

                // Move(-1) from ID=4 -> ID=3, then Move(-1) from _addedRows[0] (ID=3) -> base row ID=2.
                Ok(Method(rs, "Move", -1));
                Assert.Equal(3, IntOf(Get(fId, "Value")));
                Ok(Method(rs, "Move", -1));
                Assert.Equal(2, IntOf(Get(fId, "Value")));
                Ok(Method(rs, "Move", -1));
                Assert.Equal(1, IntOf(Get(fId, "Value")));

                // Move(4) reaches EOF cleanly; Field.Value at synthetic _addedRowEof must fail 3021 (never read stale base row).
                Ok(Method(rs, "Move", 4));
                Assert.False(BoolOf(Get(rs, "BOF")));
                Assert.True(BoolOf(Get(rs, "EOF")));
                FailsDao(Get(fId, "Value"), 3021);
                Ok(Method(rs, "Move", -1));
                Assert.Equal(4, IntOf(Get(fId, "Value")));

                // MoveLast() -> MoveNext() -> synthetic _addedRowEof (underlying Cursor still on last base row): Field.Value must fail 3021!
                Ok(Method(rs, "MoveLast"));
                Ok(Method(rs, "MoveNext"));
                Assert.False(BoolOf(Get(rs, "BOF")));
                Assert.True(BoolOf(Get(rs, "EOF")));
                FailsDao(Get(fId, "Value"), 3021);
            }
            finally
            {
                Ok(Method(rs, "Close"));
            }

            // Gate 4 Major finding regression: MovePrevious() from Cursor.Eof visits rows appended while positioned at EOF.
            SelectRecordsetObject rsEof = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT ID, V FROM T ORDER BY ID", DbOpenDynaset));
            try
            {
                DispatchObject flds = As<DispatchObject>(Get(rsEof, "Fields"));
                DispatchObject fId = As<DispatchObject>(Get(flds, "Item", "ID"));
                DispatchObject fV = As<DispatchObject>(Get(flds, "Item", "V"));

                Ok(Method(rsEof, "MoveLast"));
                Ok(Method(rsEof, "MoveNext"));
                Assert.False(BoolOf(Get(rsEof, "BOF")));
                Assert.True(BoolOf(Get(rsEof, "EOF")));

                Ok(Method(rsEof, "AddNew"));
                Ok(Put(fId, "Value", 5));
                Ok(Put(fV, "Value", 50));
                Ok(Method(rsEof, "Update"));

                Assert.False(BoolOf(Get(rsEof, "BOF")));
                Assert.True(BoolOf(Get(rsEof, "EOF")));
                Ok(Method(rsEof, "MovePrevious"));
                Assert.Equal(5, IntOf(Get(fId, "Value")));
            }
            finally
            {
                Ok(Method(rsEof, "Close"));
            }
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void SelectRecordset_move_previous_from_first_added_row_on_empty_or_all_deleted_base_enters_bof_not_eof()
    {
        // BUG-CRB-066 (R-CURSOR-1 CUR-POS/CUR-EDIT; II-07, II-12 §§10, 26):
        DBEngineObject eng = CreateEngine();
        string path = CreateFreshDb(eng, "selectrs-added-bof");
        WorkspaceObject ws = As<WorkspaceObject>(Get(As<DispatchObject>(Get(eng, "Workspaces")), "Item", 0));
        DatabaseObject db = OpenDb(ws, path);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE EmptyT (ID LONG CONSTRAINT PK_E PRIMARY KEY, V LONG)", DbFailOnError));
            SelectRecordsetObject rs = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT ID, V FROM EmptyT ORDER BY ID", DbOpenDynaset));
            try
            {
                DispatchObject flds = As<DispatchObject>(Get(rs, "Fields"));
                DispatchObject fId = As<DispatchObject>(Get(flds, "Item", "ID"));
                DispatchObject fV = As<DispatchObject>(Get(flds, "Item", "V"));

                Ok(Method(rs, "AddNew"));
                Ok(Put(fId, "Value", 10));
                Ok(Put(fV, "Value", 100));
                Ok(Method(rs, "Update"));

                Ok(Method(rs, "AddNew"));
                Ok(Put(fId, "Value", 20));
                Ok(Put(fV, "Value", 200));
                Ok(Method(rs, "Update"));

                Ok(Method(rs, "MoveFirst"));
                Assert.Equal(10, IntOf(Get(fId, "Value")));
                Assert.False(BoolOf(Get(rs, "BOF")));
                Assert.False(BoolOf(Get(rs, "EOF")));

                // MovePrevious from _addedRows[0] on empty base enters BOF=True, EOF=False (S_OK); Field.Value fails 3021.
                Ok(Method(rs, "MovePrevious"));
                Assert.True(BoolOf(Get(rs, "BOF")));
                Assert.False(BoolOf(Get(rs, "EOF")));
                FailsDao(Get(fId, "Value"), 3021);

                // MovePrevious and Move(0) at _addedRowBof fail 3021.
                FailsDao(Method(rs, "MovePrevious"), 3021);
                FailsDao(Method(rs, "Move", 0), 3021);

                // FindPrevious at _addedRowBof reports NoMatch=True and keeps BOF=True, EOF=False.
                Ok(Method(rs, "FindPrevious", "ID = 10"));
                Assert.True(BoolOf(Get(rs, "NoMatch")));
                Assert.True(BoolOf(Get(rs, "BOF")));
                Assert.False(BoolOf(Get(rs, "EOF")));

                // MoveNext from _addedRowBof lands cleanly back on _addedRows[0] (ID=10).
                Ok(Method(rs, "MoveNext"));
                Assert.False(BoolOf(Get(rs, "BOF")));
                Assert.False(BoolOf(Get(rs, "EOF")));
                Assert.Equal(10, IntOf(Get(fId, "Value")));

                // Move(-1) back to _addedRowBof, then Move(1) -> ID=10, Move(1) -> ID=20, Move(-2) -> BOF=True, EOF=False.
                Ok(Method(rs, "Move", -1));
                Assert.True(BoolOf(Get(rs, "BOF")));
                Assert.False(BoolOf(Get(rs, "EOF")));
                Ok(Method(rs, "Move", 1));
                Assert.Equal(10, IntOf(Get(fId, "Value")));
                Ok(Method(rs, "Move", 1));
                Assert.Equal(20, IntOf(Get(fId, "Value")));
                Ok(Method(rs, "Move", -2));
                Assert.True(BoolOf(Get(rs, "BOF")));
                Assert.False(BoolOf(Get(rs, "EOF")));

                // CUR-FIND (evidence/r-cursor-1b/find-empty-and-ends, evidence/r-q119-dao-find-seek-recovery/find-miss-recovery-accdb):
                // FindNext at BOF does not search (returns NoMatch=True, keeping BOF=True); FindFirst from _addedRowBof scans into added rows and finds ID=20.
                Ok(Method(rs, "FindNext", "ID = 20"));
                Assert.True(BoolOf(Get(rs, "NoMatch")));
                Assert.True(BoolOf(Get(rs, "BOF")));
                Assert.False(BoolOf(Get(rs, "EOF")));
                Ok(Method(rs, "FindFirst", "ID = 20"));
                Assert.False(BoolOf(Get(rs, "NoMatch")));
                Assert.False(BoolOf(Get(rs, "BOF")));
                Assert.False(BoolOf(Get(rs, "EOF")));
                Assert.Equal(20, IntOf(Get(fId, "Value")));
            }
            finally
            {
                Ok(Method(rs, "Close"));
            }

            // Also verify all-deleted base rows + 1 added row enters BOF=True, EOF=False on MovePrevious and recovers on MoveNext.
            Ok(Method(db, "Execute", "CREATE TABLE DelBase (ID LONG CONSTRAINT PK_DB PRIMARY KEY, V LONG)", DbFailOnError));
            Ok(Method(db, "Execute", "INSERT INTO DelBase VALUES (1, 11)", DbFailOnError));
            SelectRecordsetObject rsDel = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT ID, V FROM DelBase ORDER BY ID", DbOpenDynaset));
            try
            {
                DispatchObject flds = As<DispatchObject>(Get(rsDel, "Fields"));
                DispatchObject fId = As<DispatchObject>(Get(flds, "Item", "ID"));
                DispatchObject fV = As<DispatchObject>(Get(flds, "Item", "V"));

                Ok(Method(rsDel, "Delete"));
                Ok(Method(rsDel, "AddNew"));
                Ok(Put(fId, "Value", 2));
                Ok(Put(fV, "Value", 22));
                Ok(Method(rsDel, "Update"));

                Ok(Method(rsDel, "MoveLast"));
                Assert.Equal(2, IntOf(Get(fId, "Value")));
                Ok(Method(rsDel, "MovePrevious"));
                Assert.True(BoolOf(Get(rsDel, "BOF")));
                Assert.False(BoolOf(Get(rsDel, "EOF")));
                FailsDao(Get(fId, "Value"), 3021);
                Ok(Method(rsDel, "MoveNext"));
                Assert.False(BoolOf(Get(rsDel, "BOF")));
                Assert.False(BoolOf(Get(rsDel, "EOF")));
                Assert.Equal(2, IntOf(Get(fId, "Value")));
            }
            finally
            {
                Ok(Method(rsDel, "Close"));
            }

            // Gate 4 Minor finding regression: rolling back the sole added row while at _addedRowBof on an all-deleted
            // base restores BOF=True, EOF=True via SyncEmptyAllDeleted().
            Ok(Method(db, "Execute", "CREATE TABLE DelRb (ID LONG CONSTRAINT PK_DR PRIMARY KEY, V LONG)", DbFailOnError));
            Ok(Method(db, "Execute", "INSERT INTO DelRb VALUES (1, 11)", DbFailOnError));
            SelectRecordsetObject rsDelRb = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT ID, V FROM DelRb ORDER BY ID", DbOpenDynaset));
            try
            {
                DispatchObject flds = As<DispatchObject>(Get(rsDelRb, "Fields"));
                DispatchObject fId = As<DispatchObject>(Get(flds, "Item", "ID"));
                DispatchObject fV = As<DispatchObject>(Get(flds, "Item", "V"));

                Ok(Method(rsDelRb, "Delete"));
                Ok(Method(ws, "BeginTrans"));
                Ok(Method(rsDelRb, "AddNew"));
                Ok(Put(fId, "Value", 2));
                Ok(Put(fV, "Value", 22));
                Ok(Method(rsDelRb, "Update"));

                Ok(Method(rsDelRb, "MoveLast"));
                Ok(Method(rsDelRb, "MovePrevious"));
                Assert.True(BoolOf(Get(rsDelRb, "BOF")));
                Assert.False(BoolOf(Get(rsDelRb, "EOF")));

                Ok(Method(ws, "Rollback"));
                Assert.True(BoolOf(Get(rsDelRb, "BOF")));
                Assert.True(BoolOf(Get(rsDelRb, "EOF")));
            }
            finally
            {
                Ok(Method(rsDelRb, "Close"));
            }
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void SelectRecordset_set_absolute_position_syncs_clone_family_population()
    {
        // BUG-CRB-066 (R-CURSOR-1 CUR-POP/CUR-POS):
        DBEngineObject eng = CreateEngine();
        string path = CreateFreshDb(eng, "selectrs-abspos-clone");
        WorkspaceObject ws = As<WorkspaceObject>(Get(As<DispatchObject>(Get(eng, "Workspaces")), "Item", 0));
        DatabaseObject db = OpenDb(ws, path);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG)", DbFailOnError));
            for (int i = 1; i <= 5; i++)
            {
                Ok(Method(db, "Execute", $"INSERT INTO T VALUES ({i}, {i * 10})", DbFailOnError));
            }

            SelectRecordsetObject rs1 = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT ID, V FROM T ORDER BY ID", DbOpenDynaset));
            SelectRecordsetObject rs2 = As<SelectRecordsetObject>(Method(rs1, "Clone"));
            try
            {
                // Populate the clone family via rs1.MoveLast(); rs2 has not moved locally yet.
                Ok(Method(rs1, "MoveLast"));
                Assert.Equal(5, IntOf(Get(rs1, "RecordCount")));

                // SetAbsolutePosition on rs2 must call EnsureFamilyPopulation() before checking range!
                Ok(Put(rs2, "AbsolutePosition", 3));
                Assert.Equal(3, IntOf(Get(rs2, "AbsolutePosition")));
                DispatchObject rs2Id = As<DispatchObject>(Get(As<DispatchObject>(Get(rs2, "Fields")), "Item", "ID"));
                Assert.Equal(4, IntOf(Get(rs2Id, "Value")));
            }
            finally
            {
                Ok(Method(rs2, "Close"));
                Ok(Method(rs1, "Close"));
            }
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    private sealed class CustomQuerySink : IDisposable
    {
        private static readonly nint SinkVtbl = BuildVtbl();

        private readonly GCHandle _handle;
        private readonly nint _block;
        private readonly bool _acceptDiid;
        private readonly bool _acceptDispatch;
        private readonly Guid _diid;
        private readonly Action<int, IReadOnlyList<nint>>? _onInvoke;

        public int References { get; private set; } = 1;
        public nint Pointer => _block;

        public CustomQuerySink(bool acceptDiid, bool acceptDispatch, Guid diid, Action<int, IReadOnlyList<nint>>? onInvoke = null)
        {
            _acceptDiid = acceptDiid;
            _acceptDispatch = acceptDispatch;
            _diid = diid;
            _onInvoke = onInvoke;
            _handle = GCHandle.Alloc(this);
            _block = (nint)NativeMemory.AllocZeroed(16);
            ((nint*)_block)[0] = SinkVtbl;
            ((nint*)_block)[1] = GCHandle.ToIntPtr(_handle);
        }

        public void Dispose()
        {
            if (_handle.IsAllocated)
            {
                _handle.Free();
            }
            NativeMemory.Free((void*)_block);
        }

        private static CustomQuerySink Recover(nint self) => (CustomQuerySink)GCHandle.FromIntPtr(((nint*)self)[1]).Target!;

        private static nint BuildVtbl()
        {
            nint* v = (nint*)NativeMemory.Alloc(7, (nuint)sizeof(nint));
            v[0] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&QueryInterface;
            v[1] = (nint)(delegate* unmanaged<nint, uint>)&AddRef;
            v[2] = (nint)(delegate* unmanaged<nint, uint>)&Release;
            v[3] = (nint)(delegate* unmanaged<nint, uint*, int>)&GetTypeInfoCount;
            v[4] = (nint)(delegate* unmanaged<nint, uint, uint, nint*, int>)&GetTypeInfo;
            v[5] = (nint)(delegate* unmanaged<nint, Guid*, char**, uint, uint, int*, int>)&GetIdsOfNames;
            v[6] = (nint)(delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)&Invoke;
            return (nint)v;
        }

        [UnmanagedCallersOnly]
        private static int QueryInterface(nint self, Guid* riid, nint* ppv)
        {
            CustomQuerySink s = Recover(self);
            if (*riid == ComIids.IUnknown
                || (s._acceptDispatch && *riid == ComIids.IDispatch)
                || (s._acceptDiid && *riid == s._diid))
            {
                *ppv = self;
                s.References++;
                return HResults.S_OK;
            }
            *ppv = 0;
            return HResults.E_NOINTERFACE;
        }

        [UnmanagedCallersOnly]
        private static uint AddRef(nint self) => (uint)++Recover(self).References;

        [UnmanagedCallersOnly]
        private static uint Release(nint self) => (uint)--Recover(self).References;

        [UnmanagedCallersOnly]
        private static int GetTypeInfoCount(nint self, uint* count)
        {
            *count = 0;
            return HResults.E_NOTIMPL;
        }

        [UnmanagedCallersOnly]
        private static int GetTypeInfo(nint self, uint index, uint lcid, nint* info)
        {
            *info = 0;
            return HResults.E_NOTIMPL;
        }

        [UnmanagedCallersOnly]
        private static int GetIdsOfNames(nint self, Guid* riid, char** names, uint count, uint lcid, int* ids) => HResults.E_NOTIMPL;

        [UnmanagedCallersOnly]
        private static int Invoke(nint self, int dispId, Guid* riid, uint lcid, ushort flags, DispParams* dp, NativeVariant* result, ExcepInfo* excep, uint* argErr)
        {
            CustomQuerySink s = Recover(self);
            var ptrs = new List<nint>();
            if (dp is not null && dp->Args != 0)
            {
                NativeVariant* raw = (NativeVariant*)dp->Args;
                for (int i = (int)dp->ArgCount - 1; i >= 0; i--)
                {
                    ptrs.Add(raw[i].Pointer);
                }
            }
            s._onInvoke?.Invoke(dispId, ptrs);
            return HResults.S_OK;
        }
    }
}
