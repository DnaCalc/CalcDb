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
/// Wave 31 COM DAO behavioral parity tests covering:
/// <list type="bullet">
/// <item><c>Field3.Name</c> put (<c>r-cat-1/rename-column</c>, <c>r-cat-1b/rename-field-in-index</c>, <c>r-cat-1b/rename-field-in-relation</c>, <c>r-cat-1b/rename-field-in-validation-expr</c>, <c>r-q55-cat-pct/rename-col-idx-rel-bytes</c>, <c>r-q55-cat-pct/rename-col-val-bytes</c>, <c>r-q-cursor-dao/draft-setters-after-attach-txn</c>): TDEF column rename, <c>MSysRelationships</c> update, unrewritten <c>ValidationRule</c>, held <c>Field3</c> + <c>Fields</c> identity update, draft/attached <c>NewFieldObject</c>, and honest refusals.</item>
/// <item><c>_TableDef.Name</c> put (<c>r-q55-cat-pct/rename-table-qd-rel-bytes</c>, <c>r-cat-1b/rename-table-dependent-query</c>, <c>r-cat-1b/rename-table-in-relation</c>, <c>r-dao-1-err-1/id-held-rename</c>, <c>r-q-fmt-sort/rename-variants-accdb</c>, <c>r-q49-dt2-draftprops/held-tabledefs-dao-mutations-accdb</c>, <c>r-q-cursor-dao/draft-setters-after-attach-txn</c>): catalog + relation update, unrewritten saved <c>QueryDef</c> SQL (<c>3078</c> on open), immediate <c>TableDefs</c> relist preserving held <c>_TableDef</c> + <c>Fields</c> identity, and honest refusals.</item>
/// <item><c>ExecuteWithPendingDeferredTableDef</c> (<c>r-q56-dao-ddl-props/exec-pending-deferred-tdef-accdb</c>, <c>r-q56-dao-ddl-props/exec-pending-deferred-tdef-mdb</c>, <c>r-ado-1b/create-main</c>, <c>r-ado-1b/create-mdb</c>, <c>r-cursor-1b/create-bulk</c>): <c>Database.Execute</c> and <c>QueryDef.Execute</c> flush pending deferred <c>Fields.Append</c>/<c>TableDefs.Append</c> TDEF writes cleanly.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave31ComDaoBehTests : IDisposable
{
    private const string Cat1bIdxAccdb = "cc095f8e207636d049b8d5e8afcff06625121cad872eca665dd1dd4e4779e86a";
    private const string Cat1bPropsAccdb = "be06e19621bcda37f44443957e7765d2e0df92472ccdeca0a2b1697704944cc4";
    private const string Cat1bQdAccdb = "54d09662048f566a7c2de5f0128cf3b8891a6e0452d18f60ec7a6f247b552616";
    private const string Cat1bRelAccdb = "476bf9ec945ded0309c840bdffcd19ee8d2211039e1674ac4a0b4d5590231587";
    private const string Dao1Err1AccdbBase = "814d9ec44538034c82755f043907e7bbff8c9bcaf872ad732fdfd5680c97e248";
    private const string Dao1Err1MdbBase = "8f4f2b5dd1f85cecb29f877ff43414357c01d123756798e82f91c5777ddb540f";
    private const string EmptyAccdbFixture = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA03_1000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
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
        }
    }

    [Fact]
    public void Field_Name_put_updates_column_index_identity_and_preserves_Errors()
    {
        // Replays r-cat-1b/rename-field-in-index & r-q55-cat-pct/rename-col-idx-rel-bytes:
        // Renaming TI.A -> A2 and TI.ID -> ID2 updates TableDef, Index fields on Refresh,
        // held Field3/Fields COM identity, and SELECT readback without appending to DBEngine.Errors.
        string path = CopyFixture(Cat1bIdxAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);

        // Leave a 3376 marker in Errors to verify successful Field.Name put does not clear or touch Errors.
        _ = Method(db, "Execute", "DROP TABLE NoSuchMarker");
        Assert.Equal((short)1, ErrorCount());

        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject ti = Item(tdfs, "TI");
        DispatchObject tiFields = Recover<DispatchObject>(Ok(Get(ti, "Fields")));
        DispatchObject fa = Item(tiFields, "A");

        // Pre-hold an Index and its Fields collection across Field.Name put + Indexes.Refresh (Low 3).
        DispatchObject ixsBefore = Recover<DispatchObject>(Ok(Get(ti, "Indexes")));
        DispatchObject? ixAField0 = null;
        short preIxCount = Int16Value(Ok(Get(ixsBefore, "Count")));
        for (int i = 0; i < preIxCount && ixAField0 is null; i++)
        {
            DispatchObject ix = Item(ixsBefore, i);
            DispatchObject ixFs = Recover<DispatchObject>(Ok(Get(ix, "Fields")));
            short fCnt = Int16Value(Ok(Get(ixFs, "Count")));
            for (int j = 0; j < fCnt; j++)
            {
                DispatchObject f = Item(ixFs, j);
                if (TextValue(Ok(Get(f, "Name"))) == "A")
                {
                    ixAField0 = f;
                    break;
                }
            }
        }
        Assert.NotNull(ixAField0);

        Ok(Put(fa, "Name", "A2"));
        Assert.Equal("A2", TextValue(Ok(Get(fa, "Name"))));
        Assert.Equal((short)1, ErrorCount());

        // Old name fails 3265; new name resolves the exact same held Field3 dispatch immediately.
        AssertDaoError(Get(tiFields, "Item", "A"), 3265, "DAO.Fields");
        DispatchObject fa2 = Item(tiFields, "A2");
        Assert.Same(fa, fa2);

        DispatchObject fid = Item(tiFields, "ID");
        Ok(Put(fid, "Name", "ID2"));
        Assert.Equal("ID2", TextValue(Ok(Get(fid, "Name"))));

        // Indexes.Refresh updates pre-held IndexObject.Fields as well.
        DispatchObject ixs = Recover<DispatchObject>(Ok(Get(ti, "Indexes")));
        Ok(Method(ixs, "Refresh"));
        Assert.Equal("A2", TextValue(Ok(Get(ixAField0, "Name"))));
        bool sawIxA2 = false;
        short ixCount = Int16Value(Ok(Get(ixs, "Count")));
        for (int i = 0; i < ixCount; i++)
        {
            DispatchObject ix = Item(ixs, i);
            DispatchObject ixFields = Recover<DispatchObject>(Ok(Get(ix, "Fields")));
            short fCount = Int16Value(Ok(Get(ixFields, "Count")));
            for (int j = 0; j < fCount; j++)
            {
                if (TextValue(Ok(Get(Item(ixFields, j), "Name"))) == "A2")
                {
                    sawIxA2 = true;
                }
            }
        }
        Assert.True(sawIxA2);

        Ok(Method(db, "Close"));

        // Verify persisted rename across reopen + SQL query.
        DatabaseObject verify = OpenDaoPath(path, readOnly: true);
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(verify, "OpenRecordset", "SELECT ID2, A2 FROM TI ORDER BY ID2", 4)));
        DispatchObject rsFlds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Assert.Equal("ID2", TextValue(Ok(Get(Item(rsFlds, 0), "Name"))));
        Assert.Equal("A2", TextValue(Ok(Get(Item(rsFlds, 1), "Name"))));
        Ok(Method(rs, "Close"));
    }

    [Fact]
    public void Field_Name_put_updates_relationships_and_leaves_ValidationRule_unrewritten()
    {
        // Replays r-cat-1b/rename-field-in-relation (#11..#77) & r-cat-1b/rename-field-in-validation-expr (#11..#15):
        // Renaming PK/FK columns updates Relations after Refresh; renaming TP.Qty leaves TP.ValidationRule unrewritten.
        DatabaseObject relDb = OpenDao(Cat1bRelAccdb, readOnly: false);
        DispatchObject relTdfs = Recover<DispatchObject>(Ok(Get(relDb, "TableDefs")));
        DispatchObject parent = Item(relTdfs, "Parent");
        DispatchObject child = Item(relTdfs, "Child1");
        Ok(Put(FieldObj(parent, "ID"), "Name", "ID2"));
        Ok(Put(FieldObj(child, "PID"), "Name", "PID2"));

        DispatchObject rels = Recover<DispatchObject>(Ok(Get(relDb, "Relations")));
        Ok(Method(rels, "Refresh"));
        DispatchObject rp = Item(rels, "R_Plain");
        DispatchObject rpFields = Recover<DispatchObject>(Ok(Get(rp, "Fields")));
        DispatchObject rpf0 = Item(rpFields, 0);
        Assert.Equal("ID2", TextValue(Ok(Get(rpf0, "Name"))));
        Assert.Equal("PID2", TextValue(Ok(Get(rpf0, "ForeignName"))));
        Ok(Method(relDb, "Close"));

        string propPath = CopyFixture(Cat1bPropsAccdb, ".accdb");
        DatabaseObject propDb = OpenDaoPath(propPath, readOnly: false);
        DispatchObject propTdfs = Recover<DispatchObject>(Ok(Get(propDb, "TableDefs")));
        DispatchObject tp = Item(propTdfs, "TP");
        DispatchObject fq = FieldObj(tp, "Qty");
        Ok(Put(fq, "Name", "Qty2"));
        Assert.Equal("Qty2", TextValue(Ok(Get(fq, "Name"))));
        Assert.Equal("[Qty] < 1000", TextValue(Ok(Get(tp, "ValidationRule"))));
        // r-cat-1b/rename-field-in-validation-expr #17: held Field3 reports "" for ValidationRule until Close/reopen (#45).
        Assert.Equal("", TextValue(Ok(Get(fq, "ValidationRule"))));
        Ok(Method(propDb, "Close"));

        DatabaseObject propDb2 = OpenDaoPath(propPath, readOnly: true);
        DispatchObject propTdfs2 = Recover<DispatchObject>(Ok(Get(propDb2, "TableDefs")));
        DispatchObject tp2 = Item(propTdfs2, "TP");
        DispatchObject fq2 = FieldObj(tp2, "Qty2");
        Assert.Equal("> 0", TextValue(Ok(Get(fq2, "ValidationRule"))));
        Ok(Method(propDb2, "Close"));
    }

    [Fact]
    public void NewFieldObject_Name_put_works_before_and_after_append_to_attached_TableDef()
    {
        // Draft Field3 (CreateField before Append) stores name locally and persists at TableDefs.Append;
        // attached NewFieldObject forwards Field.Name put through its attached DefinitionFieldObject.
        DatabaseObject db = OpenDao(EmptyAccdbFixture, readOnly: false);
        DispatchObject draftTd = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "DraftF")));
        DispatchObject draftF = Recover<DispatchObject>(Ok(Method(draftTd, "CreateField", "TmpCol", 4)));
        Ok(Put(draftF, "Name", "Col1"));
        Assert.Equal("Col1", TextValue(Ok(Get(draftF, "Name"))));
        DispatchObject draftFs = Recover<DispatchObject>(Ok(Get(draftTd, "Fields")));
        Ok(Method(draftFs, "Append", draftF));
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Append", draftTd));

        // Append a second field onto the now-attached TableDef; flush deferred TDEF via Execute,
        // then rename via NewFieldObject wrapper (forwards through attached DefinitionFieldObject).
        DispatchObject liveTd = Item(tdfs, "DraftF");
        DispatchObject f2 = Recover<DispatchObject>(Ok(Method(liveTd, "CreateField", "Tmp2", 10, 20)));
        DispatchObject liveFs = Recover<DispatchObject>(Ok(Get(liveTd, "Fields")));
        Ok(Method(liveFs, "Append", f2));
        // Pre-Close Field.Name put succeeds immediately (r-q61 dao-draft-setters-after-attach-txn);
        // then flush via Execute and rename again via NewFieldObject wrapper.
        Ok(Put(f2, "Name", "Mid2"));
        Assert.Equal("Mid2", TextValue(Ok(Get(f2, "Name"))));
        Ok(Method(db, "Execute", "INSERT INTO DraftF (Col1, Mid2) VALUES (1, 'x')"));
        Ok(Put(f2, "Name", "Col2"));
        Assert.Equal("Col2", TextValue(Ok(Get(f2, "Name"))));
        AssertDaoError(Get(liveFs, "Item", "Mid2"), 3265, "DAO.Fields");
        DispatchObject col2 = Item(liveFs, "Col2");
        Assert.Equal("Col2", TextValue(Ok(Get(col2, "Name"))));
    }

    [Fact]
    public void TableDef_Name_put_updates_identity_fields_relations_and_leaves_saved_query_SQL_unrewritten()
    {
        // Replays r-dao-1-err-1/id-held-rename (#7..#41), r-q-cursor-dao/draft-setters-after-attach-txn (#11..#33),
        // r-cat-1b/rename-table-dependent-query, and r-cat-1b/rename-table-in-relation:
        string path = CopyFixture(Dao1Err1AccdbBase, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);
        DBEngineObject eng = OpenEngine();
        DispatchObject wss = Recover<DispatchObject>(Ok(Get(eng, "Workspaces")));
        DispatchObject ws = Item(wss, 0);

        Ok(Method(db, "Execute", "CREATE TABLE R (A LONG, B TEXT(5))"));
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject r1 = Item(tdfs, "R");
        DispatchObject rfl = Recover<DispatchObject>(Ok(Get(r1, "Fields")));
        DispatchObject fa = Item(rfl, "A");
        DispatchObject fb = Item(rfl, "B");

        Ok(Put(r1, "Name", "R2"));
        Assert.Equal("R2", TextValue(Ok(Get(r1, "Name"))));
        Assert.Equal("A", TextValue(Ok(Get(fa, "Name"))));
        Assert.Equal("R2", TextValue(Ok(Get(fa, "SourceTable"))));

        // Without Refresh(), TableDefs immediately removes "R" (3265) and returns the same held dispatch for "R2".
        AssertDaoError(Get(tdfs, "Item", "R"), 3265, "DAO.TableDefs");
        DispatchObject r2 = Item(tdfs, "R2");
        Assert.Same(r1, r2);

        // Held Field3 from before table rename remains live for Field.Name put (r-q-cursor-dao/draft-setters-after-attach-txn).
        Ok(Put(fb, "Name", "B2"));
        Assert.Equal("B2", TextValue(Ok(Get(fb, "Name"))));
        Assert.Equal("R2", TextValue(Ok(Get(fb, "SourceTable"))));

        // SQL DROP + CREATE of same name R2, Refresh keeps r1 COM identity; TableDefs.Delete invalidates it (3420).
        Ok(Method(db, "Execute", "DROP TABLE R2"));
        Assert.Equal("R2", TextValue(Ok(Get(r1, "Name"))));
        Ok(Method(db, "Execute", "CREATE TABLE R2 (A LONG, B TEXT(5))"));
        Ok(Method(tdfs, "Refresh"));
        Assert.Same(r1, Item(tdfs, "R2"));

        Ok(Method(tdfs, "Delete", "R2"));
        AssertDaoError(Get(r2, "Name"), 3420, "DAO.TableDef");
        _ = ws;
        Ok(Method(db, "Close"));

        // Relation table rename & saved QueryDef non-rewrite (r-cat-1b/rename-table-dependent-query, rename-table-in-relation).
        // CreateQueryDef before TableDef.Name/Field.Name put leaves DeferredCatalogCommitKind.QueryDef pending;
        // both renames flush it cleanly (r-cat-1/rename-column, r-cat-1b/rename-table-dependent-query).
        DatabaseObject qdDb = OpenDao(Cat1bQdAccdb, readOnly: false);
        DispatchObject createdQd = Recover<DispatchObject>(Ok(Method(qdDb, "CreateQueryDef", "QDepNew", "SELECT ID, A FROM T;")));
        _ = createdQd;
        DispatchObject qdTdfs = Recover<DispatchObject>(Ok(Get(qdDb, "TableDefs")));
        DispatchObject qdT = Item(qdTdfs, "T");
        Ok(Put(FieldObj(qdT, "A"), "Name", "A2"));
        Ok(Put(qdT, "Name", "TRenamed"));
        DispatchObject qds = Recover<DispatchObject>(Ok(Get(qdDb, "QueryDefs")));
        DispatchObject qSel = Item(qds, "QSel");
        Assert.Contains("FROM T", TextValue(Ok(Get(qSel, "SQL"))), StringComparison.OrdinalIgnoreCase);
        AssertDaoError(Method(qdDb, "OpenRecordset", "QSel", 4), 3078, "DAO.Database");
        Ok(Method(qdDb, "Close"));

        DatabaseObject relDb = OpenDao(Cat1bRelAccdb, readOnly: false);
        DispatchObject relTdfs = Recover<DispatchObject>(Ok(Get(relDb, "TableDefs")));
        Ok(Put(Item(relTdfs, "Parent"), "Name", "ParentRenamed"));
        DispatchObject rels = Recover<DispatchObject>(Ok(Get(relDb, "Relations")));
        Ok(Method(rels, "Refresh"));
        Assert.Equal("ParentRenamed", TextValue(Ok(Get(Item(rels, "R_Plain"), "Table"))));
    }

    [Fact]
    public void Field_and_TableDef_Name_put_refuse_unrecorded_variants_and_modes_honestly()
    {
        // Unrecorded sub-cases stay refused with NotImplemented (MDB, BeginTrans, open recordset, system/dup/invalid/variant/RO):
        // 1. Jet 4 MDB rename
        DatabaseObject mdb = OpenDaoPath(CopyFixture(Dao1Err1MdbBase, ".mdb"), readOnly: false);
        Ok(Method(mdb, "Execute", "CREATE TABLE M (A LONG)"));
        DispatchObject mTdfs = Recover<DispatchObject>(Ok(Get(mdb, "TableDefs")));
        Ok(Method(mTdfs, "Refresh"));
        DispatchObject mT = Item(mTdfs, "M");
        DispatchObject mF = FieldObj(mT, "A");
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(mF, "Name", "A2")).Kind);
        // r-q76-lab-ready-gate/jet4-mdb-ddl-fields-delete-rename-relations-and-union (589e0df79e.a1 call 47):
        // Standalone shared Jet 4 MDB TableDef.Name put renames cleanly.
        Ok(Put(mT, "Name", "M2"));
        Assert.Equal("M2", TextValue(Ok(Get(mT, "Name"))));
        Ok(Method(mdb, "Close"));

        // 2. ACCDB shared RW: duplicate/invalid name, non-BSTR, system table, BeginTrans, open recordset, index field
        DatabaseObject db = OpenDao(Cat1bIdxAccdb, readOnly: false);
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject ti = Item(tdfs, "TI");
        DispatchObject fa = FieldObj(ti, "A");

        // Duplicate/invalid Field/TableDef names and system TableDef rename are recorded in r-q60-ready-gate/rename-variants-and-enum-mutation-accdb:
        Failure dupFieldFail = Fail(Put(fa, "Name", "B"));
        Assert.Equal(FailureKind.Dao, dupFieldFail.Kind);
        Assert.Equal(unchecked((int)0x800A0C77), dupFieldFail.Scode); // DAO 3191 (call 91)
        Assert.Equal("DAO.Field", dupFieldFail.Source);
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(fa, "Name", "")).Kind);
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(fa, "Name", DBNull.Value)).Kind);
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(fa, "Name", 42)).Kind);

        Failure dupTableFail = Fail(Put(ti, "Name", "MSysObjects"));
        Assert.Equal(FailureKind.Dao, dupTableFail.Kind);
        Assert.Equal(unchecked((int)0x800A0BC2), dupTableFail.Scode); // DAO 3010 (call 50)
        Assert.Equal("DAO.TableDef", dupTableFail.Source);
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(ti, "Name", "")).Kind);
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(ti, "Name", DBNull.Value)).Kind);
        Failure sysTableFail = Fail(Put(Item(tdfs, "MSysObjects"), "Name", "M2"));
        Assert.Equal(FailureKind.Dao, sysTableFail.Kind);
        Assert.Equal(unchecked((int)0x800A0BD9), sysTableFail.Scode); // DAO 3033 (call 60)
        Assert.Equal("DAO.TableDef", sysTableFail.Source);

        // Index field Name put (_table is null)
        DispatchObject ixs = Recover<DispatchObject>(Ok(Get(ti, "Indexes")));
        DispatchObject ix0 = Item(ixs, 0);
        DispatchObject ixField0 = FieldObj(ix0, 0);
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(ixField0, "Name", "Bad")).Kind);

        // Open recordset hold (SharedHold)
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "TI", 4)));
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(fa, "Name", "A2")).Kind);
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(ti, "Name", "TI2")).Kind);
        Ok(Method(rs, "Close"));

        // BeginTrans
        Ok(Method(OpenEngine(), "BeginTrans"));
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(fa, "Name", "A2")).Kind);
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(ti, "Name", "TI2")).Kind);
        Ok(Method(OpenEngine(), "Rollback"));
        Ok(Method(db, "Close"));

        // Read-only Database
        DatabaseObject ro = OpenDao(Cat1bIdxAccdb, readOnly: true);
        DispatchObject roT = Item(Recover<DispatchObject>(Ok(Get(ro, "TableDefs"))), "TI");
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(FieldObj(roT, "A"), "Name", "A2")).Kind);
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(roT, "Name", "TI2")).Kind);
        Ok(Method(ro, "Close"));

        // Duplicate/invalid Field/TableDef rename must not flush a pending DeferredCatalogCommitKind.QueryDef (Medium 2).
        DatabaseObject qdPendDb = OpenDao(Cat1bIdxAccdb, readOnly: false);
        _ = Ok(Method(qdPendDb, "CreateQueryDef", "QPend", "SELECT ID FROM TI;"));
        Assert.True(qdPendDb.Workspace.Transactions.TryPeekDeferredCatalogCommit(qdPendDb.Cache, out _));
        DispatchObject qdPendTi = Item(Recover<DispatchObject>(Ok(Get(qdPendDb, "TableDefs"))), "TI");
        Assert.NotNull(Fail(Put(FieldObj(qdPendTi, "A"), "Name", "B")));
        Assert.True(qdPendDb.Workspace.Transactions.TryPeekDeferredCatalogCommit(qdPendDb.Cache, out _));
        Assert.NotNull(Fail(Put(qdPendTi, "Name", "MSysObjects")));
        Assert.True(qdPendDb.Workspace.Transactions.TryPeekDeferredCatalogCommit(qdPendDb.Cache, out _));
    }

    [Fact]
    public void Execute_after_Fields_Append_decimal_flushes_pending_TDEF_and_inserts_rows()
    {
        // Replays r-ado-1b/create-main (#5..#22) & r-cursor-1b/create-bulk (#32..#45):
        // Fields.Append of dbDecimal(20) followed immediately by Database.Execute(INSERT) & QueryDef.Execute(INSERT).
        string path = TempPath(".accdb");
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, Code TEXT(10), L LONG)"));
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject td = Item(tdfs, "T");
        DispatchObject decField = Recover<DispatchObject>(Ok(Method(td, "CreateField", "N", 20)));
        Ok(Method(Recover<DispatchObject>(Ok(Get(td, "Fields"))), "Append", decField));

        Ok(Method(db, "Execute", "INSERT INTO T (ID, Code, L, N) VALUES (1, 'a1', 10, 3)"));

        // Also verify QueryDef.Execute flushes a pending deferred TableDef write cleanly.
        DispatchObject longField2 = Recover<DispatchObject>(Ok(Method(td, "CreateField", "L2", 4)));
        Ok(Method(Recover<DispatchObject>(Ok(Get(td, "Fields"))), "Append", longField2));
        DispatchObject qd = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS pL LONG; INSERT INTO T (ID, Code, L, L2) VALUES (2, 'b2', pL, 45);")));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(qd, "Parameters"))), "pL"), "Value", 20));
        Ok(Method(qd, "Execute", 128));
        Ok(Method(db, "Close"));

        DatabaseObject verify = OpenDaoPath(path, readOnly: true);
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(verify, "OpenRecordset", "SELECT ID, Code FROM T ORDER BY ID", 4)));
        Assert.Equal(1, Int32Value(Ok(Get(FieldObj(rs, "ID"), "Value"))));
        Ok(Method(rs, "MoveNext"));
        Assert.Equal(2, Int32Value(Ok(Get(FieldObj(rs, "ID"), "Value"))));
        Ok(Method(rs, "Close"));
    }

    private short ErrorCount() => Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(OpenEngine(), "Errors"))), "Count")));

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

    private DatabaseObject OpenDao(string sha256, bool readOnly) =>
        OpenDaoPath(CopyFixture(sha256, ".accdb"), readOnly);

    private DatabaseObject OpenDaoPath(string path, bool readOnly)
    {
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "OpenDatabase", path, false, readOnly)));
        _databases.Add(db);
        return db;
    }

    private string CopyFixture(string sha256, string extension)
    {
        string path = TempPath(extension);
        File.WriteAllBytes(path, ArtifactStore.ForRepository(RepoRoot()).ReadAll(sha256));
        return path;
    }

    private string TempPath(string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w31-{Guid.NewGuid():N}{extension}");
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

    private DispatchObject FieldObj(DispatchObject owner, object key) =>
        Item(Recover<DispatchObject>(Ok(Get(owner, "Fields"))), key);

    private CallResult Method(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.Method, args);

    private CallResult Get(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.PropertyGet, args);

    private CallResult Put(DispatchObject target, string member, object? value) =>
        Call(target, member, InvokeKind.PropertyPut, value);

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
            case DBNull:
                cell->Vt = (ushort)VarType.Null;
                break;
            case bool b:
                cell->Vt = (ushort)VarType.Bool;
                cell->Int64 = b ? -1 : 0;
                break;
            case int i:
                cell->Vt = (ushort)VarType.I4;
                cell->Int64 = i;
                break;
            case double d:
                cell->Vt = (ushort)VarType.R8;
                cell->Double = d;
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

    private static Failure Fail(CallResult result)
    {
        Assert.NotNull(result.Failure);
        return result.Failure!;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add(result.Scalar.Pointer);
        return obj;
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

    private static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short val = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static void AssertDaoError(CallResult result, int number, string expectedSource)
    {
        Assert.NotNull(result.Failure);
        Assert.True(result.Failure!.Kind == FailureKind.Dao, $"Expected Dao {number}, got {result.Failure.Kind}: {result.Failure.Description}");
        Assert.Equal(number, result.Failure.Number);
        Assert.Equal(expectedSource, result.Failure.Source);
    }
}
