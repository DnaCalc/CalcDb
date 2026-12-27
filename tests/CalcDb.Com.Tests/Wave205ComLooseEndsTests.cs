using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoxCatalogObject = CalcDb.Com.Ado.AdoxCatalogObject;
using AdoxKeyObject = CalcDb.Com.Ado.AdoxKeyObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 205 Track 2 (<c>R-DAO-1</c>, <c>R-ADO-1</c>, <c>R-CAT-1</c>, <c>W-08</c>, <c>W-09</c>):
/// Surgical COM parity fixes from Checkpoint 65:
/// <list type="bullet">
///   <item><c>evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb</c> (<c>88d96758fb.a1</c> calls 80, 161, 268):
///     table-type <c>Recordset.Collect</c> on no current record (after <c>Seek</c> <c>NoMatch</c>) fails 3021 (<c>0x800A0BCD</c>)
///     with source <c>"DAO.Recordset"</c> and no <c>IErrorInfo</c>, while <c>Field.Value</c> keeps <c>"DAO.Field"</c> with <c>IErrorInfo</c>.</item>
///   <item><c>evidence/r-q109-ready-gate/lock-xproc-v12-and-adox-persist-edges-accdb-mdb</c> (<c>8efbd67ea8.a1</c> calls 238[0].2, 383[0].2):
///     <c>ADOX.Key.RelatedTable</c> on an existing non-FK primary key returns <c>VT_BSTR</c> with a null BSTR pointer (<c>bstrVal == 0</c>).</item>
///   <item><c>evidence/r-q-fmt-sort/query-props-accdb</c> (<c>06338a8d15.a1</c> calls 51, 52, 63, 65[4].0, 65[4].1):
///     after the <c>QueryDef</c> returned by <c>CreateQueryDef("Q5", "UPDATE T SET A = 'x';")</c> is closed and released,
///     a fresh <c>QueryDef</c> materialized from <c>db.QueryDefs</c> in the same session reports <c>Type = 48</c> (<c>dbQUpdate</c>),
///     while the initially held wrapper keeps <c>Type = 0</c> (<c>evidence/r-cat-1b/qd-view-update</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave205ComLooseEndsTests : ComManagedTestBase
{
    private const int DbFailOnError = 128;
    private readonly List<nint> _adoxHeld = [];

    private AdoxCatalogObject CreateAdoxCatalog()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        _adoxHeld.Add(ptr);
        return ComObject.Recover<AdoxCatalogObject>(ptr);
    }

    private AdoxKeyObject CreateAdoxKey()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxKeyObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        _adoxHeld.Add(ptr);
        return ComObject.Recover<AdoxKeyObject>(ptr);
    }

    public override void Dispose()
    {
        foreach (nint ptr in _adoxHeld)
        {
            Marshal.Release(ptr);
        }
        _adoxHeld.Clear();
        base.Dispose();
    }

    private static void ReadRawVariant(CallResult result, Action<NativeVariant> inspect)
    {
        Assert.Null(result.Failure);
        if (result.HasScalar)
        {
            try
            {
                inspect(result.Scalar);
            }
            finally
            {
                result.ReleaseUntaken();
            }
            return;
        }
        Assert.NotNull(result.Value);
        using (result.Value)
        {
            inspect(*result.Value!.Pointer);
        }
    }

    private (T Obj, nint RawPtr) RecoverWithPtr<T>(CallResult result) where T : ComObject
    {
        Assert.Null(result.Failure);
        if (result.HasScalar)
        {
            nint p = result.Scalar.Pointer;
            Assert.NotEqual(0, p);
            return (ComObject.Recover<T>(p), p);
        }
        using OwnedVariant owned = result.Value!;
        NativeVariant raw = default;
        owned.TransferTo(&raw);
        nint ptr = raw.Pointer;
        Assert.NotEqual(0, ptr);
        return (ComObject.Recover<T>(ptr), ptr);
    }

    [Theory]
    [InlineData(DbVersion120, ".accdb")]
    [InlineData(DbVersion40, ".mdb")]
    public void Recordset_collect_no_current_record_uses_dao_recordset_without_error_info_while_field_value_keeps_dao_field(
        int dbVersion,
        string ext)
    {
        // Replays evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb (88d96758fb.a1 calls 78, 79, 80, 266, 267, 268).
        string path = TempPath($"w205-collect-3021{ext}");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = CreateDaoDatabase(path, dbVersion, engine: eng);
        Ok(Method(db, "Execute", "CREATE TABLE TM (ID LONG CONSTRAINT PK_TM PRIMARY KEY, S TEXT(20))", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO TM VALUES (1, 'alpha')", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO TM VALUES (2, 'beta')", DbFailOnError));

        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "TM", DbOpenTable)));
        Ok(Put(rs, "Index", "PK_TM"));

        // Matching Seek positions on a valid row: Collect(0) returns 1.
        Ok(Method(rs, "Seek", "=", 1));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(1, Int32Value(Ok(Get(rs, "Collect", 0))));

        // Non-matching Seek leaves NoMatch = True and no current record.
        Ok(Method(rs, "Seek", "=", 999));
        Assert.True(BoolValue(Ok(Get(rs, "NoMatch"))));

        // Collect(0) fails 3021 from "DAO.Recordset" without IErrorInfo (88d96758fb.a1 calls 80, 161, 268).
        Failure collectFail = Fail(Get(rs, "Collect", 0));
        Assert.Equal(unchecked((int)0x800A0BCD), collectFail.Scode);
        Assert.Equal("DAO.Recordset", collectFail.Source);
        Assert.Equal("No current record.", collectFail.Description);
        Assert.Equal("jeterr40.chm", collectFail.HelpFile);
        Assert.Equal(5003021, collectFail.HelpContext);
        Assert.False(collectFail.PublishesErrorInfo);

        // Control neighbour 1: Field.Value on the exact same no-current-record position keeps "DAO.Field" + IErrorInfo.
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject f0 = Recover<DispatchObject>(Ok(Get(flds, "Item", 0)));
        Failure fieldFail = Fail(Get(f0, "Value"));
        Assert.Equal(unchecked((int)0x800A0BCD), fieldFail.Scode);
        Assert.Equal("DAO.Field", fieldFail.Source);
        Assert.Equal("No current record.", fieldFail.Description);
        Assert.True(fieldFail.PublishesErrorInfo);

        // Control neighbour 2: Collect with missing ordinal/name still fails 3265 from "DAO.Fields" without IErrorInfo.
        Failure missingFail = Fail(Get(rs, "Collect", 99));
        Assert.Equal(unchecked((int)0x800A0CC1), missingFail.Scode);
        Assert.Equal("DAO.Fields", missingFail.Source);
        Assert.False(missingFail.PublishesErrorInfo);

        // Control neighbour 3: Collect PUT without Edit/AddNew still fails 3020 from "DAO.Field" without IErrorInfo
        // (evidence/r-q92-ready-gate/dao-collect-put-table-and-select-accdb-mdb 89b44ef035.a1).
        Ok(Method(rs, "Seek", "=", 1));
        Failure putFail = Fail(Put(rs, "Collect", 1, "gamma"));
        Assert.Equal(unchecked((int)0x800A0BCC), putFail.Scode);
        Assert.Equal("DAO.Field", putFail.Source);
        Assert.False(putFail.PublishesErrorInfo);

        // Control neighbour 4: Collect after Rollback invalidates the cursor refuses cleanly by name.
        DispatchObject ws = Item(Recover<DispatchObject>(Ok(Get(eng, "Workspaces"))), 0);
        Ok(Method(ws, "BeginTrans"));
        DispatchObject rsTxn = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "TM", DbOpenTable)));
        Ok(Method(ws, "Rollback"));
        Failure rollbackFail = Fail(Get(rsTxn, "Collect", 0));
        Assert.Equal(FailureKind.NotModelled, rollbackFail.Kind);

        Ok(Method(rs, "Close"));
        Ok(Method(db, "Close"));
    }

    [Theory]
    [InlineData(DbVersion120, ".accdb")]
    [InlineData(DbVersion40, ".mdb")]
    public void Adox_key_related_table_returns_null_bstr_pointer_when_unset_and_non_null_when_set(
        int dbVersion,
        string ext)
    {
        // Replays evidence/r-q109-ready-gate/lock-xproc-v12-and-adox-persist-edges-accdb-mdb (8efbd67ea8.a1 calls 238[0].0, 238[0].1, 238[0].2, 383[0].0, 383[0].1, 383[0].2).
        string path = TempPath($"w205-adox-relatedtable{ext}");
        DatabaseObject db = CreateDaoDatabase(path, dbVersion);
        Ok(Method(db, "Execute", "CREATE TABLE Rich (ID LONG CONSTRAINT PK_Rich PRIMARY KEY, Name TEXT(20))", DbFailOnError));
        Ok(Method(db, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        AdoxCatalogObject cat = CreateAdoxCatalog();
        Ok(PutRef(cat, "ActiveConnection", cn));

        DispatchObject tbs = Recover<DispatchObject>(Ok(Get(cat, "Tables")));
        DispatchObject tRich = Recover<DispatchObject>(Ok(Get(tbs, "Item", "Rich")));
        DispatchObject keys = Recover<DispatchObject>(Ok(Get(tRich, "Keys")));
        Assert.Equal(1, Int32Value(Ok(Get(keys, "Count"))));
        DispatchObject pkKey = Recover<DispatchObject>(Ok(Get(keys, "Item", 0)));
        Assert.Equal("PK_Rich", TextValue(Ok(Get(pkKey, "Name"))));
        Assert.Equal(1, Int32Value(Ok(Get(pkKey, "Type"))));

        // Primary key RelatedTable MUST be VT_BSTR with Pointer == 0 (null BSTR pointer), not an allocated empty BSTR "".
        ReadRawVariant(Get(pkKey, "RelatedTable"), v =>
        {
            Assert.Equal((ushort)VarType.Bstr, v.Vt);
            Assert.Equal(0, v.Pointer);
        });

        // Inferred neighbour: standalone unset ADOX.Key also returns a null BSTR pointer before PutRelatedTable.
        AdoxKeyObject draftKey = CreateAdoxKey();
        ReadRawVariant(Get(draftKey, "RelatedTable"), v =>
        {
            Assert.Equal((ushort)VarType.Bstr, v.Vt);
            Assert.Equal(0, v.Pointer);
        });

        // Control neighbour 2: once RelatedTable is set to a non-empty table name (FK key), it returns a non-null BSTR.
        Ok(Put(draftKey, "Type", 2));
        Ok(Put(draftKey, "RelatedTable", "Rich"));
        ReadRawVariant(Get(draftKey, "RelatedTable"), v =>
        {
            Assert.Equal((ushort)VarType.Bstr, v.Vt);
            Assert.NotEqual(0, v.Pointer);
            Assert.Equal("Rich", Marshal.PtrToStringBSTR(v.Pointer));
        });

        Ok(Method(cn, "Close"));
    }

    [Theory]
    [InlineData(DbVersion120, ".accdb")]
    [InlineData(DbVersion40, ".mdb")]
    public void Saved_update_querydef_keeps_type_0_while_held_and_reports_48_when_refetched_in_same_session(
        int dbVersion,
        string ext)
    {
        // Replays evidence/r-q-fmt-sort/query-props-accdb (06338a8d15.a1 calls 39, 51, 52, 63, 65[0].1, 65[4].0, 65[4].1)
        // and verifies evidence/r-cat-1b/qd-view-update + evidence/r-cat-1b/qd-sql-change-type-tracking stay intact.
        string path = TempPath($"w205-qdef-type48{ext}");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = CreateDaoDatabase(path, dbVersion, engine: eng);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, A TEXT(20))", DbFailOnError));

        // 1. Q1 (SELECT): created, closed, released -> fresh QueryDefs item reports Type = 0.
        (QueryDefObject q1Created, nint q1Ptr) = RecoverWithPtr<QueryDefObject>(Method(db, "CreateQueryDef", "Q1", "SELECT * FROM T;"));
        Assert.Equal(0, Int16Value(Ok(Get(q1Created, "Type"))));
        Ok(Method(q1Created, "Close"));
        Marshal.Release(q1Ptr);

        // 2. Q5 (UPDATE): created, closed, released BEFORE db.QueryDefs is touched -> fresh QueryDefs item reports Type = 48 (dbQUpdate).
        (QueryDefObject q5Created, nint q5Ptr) = RecoverWithPtr<QueryDefObject>(Method(db, "CreateQueryDef", "Q5", "UPDATE T SET A = 'x';"));
        Assert.Equal(0, Int16Value(Ok(Get(q5Created, "Type"))));
        Ok(Method(q5Created, "Close"));
        Marshal.Release(q5Ptr);

        // 3. QHeldUpd (UPDATE): kept alive while db.QueryDefs is fetched -> same COM identity, keeps Type = 0 while held
        //    (evidence/r-cat-1b/qd-view-update), then reports Type = 48 once both refs are released and re-fetched.
        (QueryDefObject qHeld, nint qHeldPtr) = RecoverWithPtr<QueryDefObject>(Method(db, "CreateQueryDef", "QHeldUpd", "UPDATE T SET A = 'y';"));
        Assert.Equal(0, Int16Value(Ok(Get(qHeld, "Type"))));

        DefinitionCollection qdfs = Recover<DefinitionCollection>(Ok(Get(db, "QueryDefs")));

        QueryDefObject q1Fresh = Recover<QueryDefObject>(Ok(Get(qdfs, "Item", "Q1")));
        Assert.Equal("Q1", TextValue(Ok(Get(q1Fresh, "Name"))));
        Assert.Equal(0, Int16Value(Ok(Get(q1Fresh, "Type"))));

        QueryDefObject q5Fresh = Recover<QueryDefObject>(Ok(Get(qdfs, "Item", "Q5")));
        Assert.Equal("Q5", TextValue(Ok(Get(q5Fresh, "Name"))));
        Assert.Equal(48, Int16Value(Ok(Get(q5Fresh, "Type"))));
        DispatchObject q5Props = Recover<DispatchObject>(Ok(Get(q5Fresh, "Properties")));
        DispatchObject q5TypeProp = Recover<DispatchObject>(Ok(Get(q5Props, "Item", "Type")));
        Assert.Equal(48, Int16Value(Ok(Get(q5TypeProp, "Value"))));

        (QueryDefObject qHeldLooked, nint qHeldLookedPtr) = RecoverWithPtr<QueryDefObject>(Get(qdfs, "Item", "QHeldUpd"));
        Assert.Same(qHeld, qHeldLooked);
        Assert.Equal(0, Int16Value(Ok(Get(qHeldLooked, "Type"))));
        Marshal.Release(qHeldLookedPtr);
        Marshal.Release(qHeldPtr);

        QueryDefObject qHeldFresh = Recover<QueryDefObject>(Ok(Get(qdfs, "Item", "QHeldUpd")));
        Assert.Equal(48, Int16Value(Ok(Get(qHeldFresh, "Type"))));

        // Control neighbour: held SELECT QueryDef whose SQL is rewritten to UPDATE keeps Type = 0 on that held wrapper
        // (evidence/r-cat-1b/qd-sql-change-type-tracking), and reports 48 after Close + reopen.
        Ok(Put(q1Fresh, "SQL", "UPDATE T SET A = 'z';"));
        Assert.Equal(0, Int16Value(Ok(Get(q1Fresh, "Type"))));

        Ok(Method(db, "Close"));

        DatabaseObject dbReopen = OpenDaoPath(path, exclusive: false, readOnly: true, engine: eng);
        DefinitionCollection qdfsReopen = Recover<DefinitionCollection>(Ok(Get(dbReopen, "QueryDefs")));
        Assert.Equal(48, Int16Value(Ok(Get(Recover<QueryDefObject>(Ok(Get(qdfsReopen, "Item", "Q1"))), "Type"))));
        Assert.Equal(48, Int16Value(Ok(Get(Recover<QueryDefObject>(Ok(Get(qdfsReopen, "Item", "Q5"))), "Type"))));
        Assert.Equal(48, Int16Value(Ok(Get(Recover<QueryDefObject>(Ok(Get(qdfsReopen, "Item", "QHeldUpd"))), "Type"))));
        Ok(Method(dbReopen, "Close"));
    }
}
