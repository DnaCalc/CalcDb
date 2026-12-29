using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 35 pure-COM DAO and ADO parity tests covering COM-owned improvements and explicit guards for
/// unowned/undecided deliverables:
/// <list type="bullet">
/// <item><c>r-act-1-meta/support-dao-objects</c>: <c>IConnectionPointContainer</c> QI support matrix on DAO objects.</item>
/// <item><c>r-cat-1/drop-column</c> (22[1].1) &amp; <c>r-cat-1/nested-querydef</c> (18[0].1): dropped base-table column Type 9 vs nested-query Type 0.</item>
/// <item><c>r-cat-1/select-star</c>: pre-open <c>QueryDef.Fields</c> snapshot survives <c>OpenRecordset</c> and stays distinct from post-open-only access.</item>
/// <item><c>r-cat-1/names</c> (143[6..8]): <c>Database.TableDefs</c> enumeration follows database collation order.</item>
/// <item><c>r-cat-1b/index-dao-create-flags</c> (#48) &amp; <c>r-q-cursor-dao/draft-setters-after-attach-txn</c> (#19): <c>NewIndex.Clustered</c> put and <c>DefinitionField.Size</c> 3219.</item>
/// <item><c>r-cursor-1b/option-join-addnew-delete</c> (#83): join dynaset <c>AddNew</c> discards prior aborted join <c>AddNew</c> buffer.</item>
/// <item><c>r-def-cursor-dao/delete-by-other-cursor-current-row</c> (#122-#161): writable ACCDB single-table SELECT dynaset <c>Clone</c> at transaction depth 1.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave35ComDaoAdoParityTests : IDisposable
{
    private const string SupportDaoAccdb = "a867cc3246834b57ed4e1209749e8b1007e37743fb0ab3189d59de7374a5da24";
    private const string Cat1QueriesAccdb = "d53c7ee6e0f16c69107e0be625e15f985312a22f5c03c74b05cb7f6744550b01";
    private const string Cat1EmptyAccdb = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string Cat1bIndexAccdb = "c875186a30d15756bfd03332da860ad60a9f6e14c470d0cf585e5617d8ae08a3";
    private const string QCursorDaoAccdb = "37cb1596da09f7b6ba43f90571a8d381a057852eb7d762c73044c0a839134012";
    private const string Cursor1bJoinAccdb = "47f8fa36bfcd0df6185061dc39e47fd46cdac20f372942f9a8ff3a177a8bfbf6";
    private const string DefCursorDaoAccdb = "e6c0d23cc00a646991cc7c6cabd74305f2bc15ce8267745527e686ac13dd8dc0";

    private static readonly Guid IidSupportErrorInfo = new("DF0B3D60-548F-101B-8E65-08002B2BD119");
    private static readonly Guid IidConnectionPointContainer = new("B196B284-BAB4-101A-B69C-00AA00341D07");

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA03_5000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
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
    public void Dao_connection_point_container_and_support_error_info_match_support_dao_objects()
    {
        // Replays r-act-1-meta/support-dao-objects: ISupportErrorInfo S_OK on all 9 objects;
        // IConnectionPointContainer S_OK on Workspace, Database, Recordset, SelectRecordset and E_NOINTERFACE on the rest.
        DBEngineObject eng = OpenEngine();
        DispatchObject wss = Recover<DispatchObject>(Ok(Get(eng, "Workspaces")));
        WorkspaceObject ws = Recover<WorkspaceObject>(Ok(Get(wss, "Item", 0)));
        DatabaseObject db = OpenDao(SupportDaoAccdb, readOnly: true);
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        RecordsetObject rsTable = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "T", 4)));
        SelectRecordsetObject rsSelect = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T", 4)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rsSelect, "Fields")));
        DispatchObject f0 = Item(flds, 0);
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(eng, "Errors")));

        AssertQi(eng, IidSupportErrorInfo, HResults.S_OK);
        AssertQi(wss, IidSupportErrorInfo, HResults.S_OK);
        AssertQi(ws, IidSupportErrorInfo, HResults.S_OK);
        AssertQi(db, IidSupportErrorInfo, HResults.S_OK);
        AssertQi(tds, IidSupportErrorInfo, HResults.S_OK);
        AssertQi(rsTable, IidSupportErrorInfo, HResults.S_OK);
        AssertQi(rsSelect, IidSupportErrorInfo, HResults.S_OK);
        AssertQi(flds, IidSupportErrorInfo, HResults.S_OK);
        AssertQi(f0, IidSupportErrorInfo, HResults.S_OK);
        AssertQi(errs, IidSupportErrorInfo, HResults.S_OK);

        AssertQi(eng, IidConnectionPointContainer, HResults.E_NOINTERFACE);
        AssertQi(wss, IidConnectionPointContainer, HResults.E_NOINTERFACE);
        AssertQi(ws, IidConnectionPointContainer, HResults.S_OK);
        AssertQi(db, IidConnectionPointContainer, HResults.S_OK);
        AssertQi(tds, IidConnectionPointContainer, HResults.E_NOINTERFACE);
        AssertQi(rsTable, IidConnectionPointContainer, HResults.S_OK);
        AssertQi(rsSelect, IidConnectionPointContainer, HResults.S_OK);
        AssertQi(flds, IidConnectionPointContainer, HResults.E_NOINTERFACE);
        AssertQi(f0, IidConnectionPointContainer, HResults.E_NOINTERFACE);
        AssertQi(errs, IidConnectionPointContainer, HResults.E_NOINTERFACE);

        Ok(Method(rsSelect, "Close"));
        Ok(Method(rsTable, "Close"));
    }

    [Fact]
    public void QueryDef_dropped_base_column_reports_type_9_and_preopen_select_star_snapshot_survives_open()
    {
        // 1. r-cat-1/drop-column calls 5, 16, 21-22: dropped base-table column B reports Type = 9 (dbBinary),
        // while surviving base column ID still resolves Type = 4 (dbLong).
        DatabaseObject dbDrop = OpenDao(Cat1QueriesAccdb, readOnly: false);
        QueryDefObject qDep = Recover<QueryDefObject>(Ok(Method(dbDrop, "CreateQueryDef", "QDep", "SELECT ID, B FROM T;")));
        Ok(Method(dbDrop, "Execute", "ALTER TABLE T DROP COLUMN B"));
        DispatchObject dropFields = Recover<DispatchObject>(Ok(Get(qDep, "Fields")));
        Assert.Equal((short)2, Int16Value(Ok(Get(dropFields, "Count"))));
        DispatchObject df0 = Item(dropFields, 0);
        Assert.Equal("ID", TextValue(Ok(Get(df0, "Name"))));
        Assert.Equal((short)4, Int16Value(Ok(Get(df0, "Type"))));
        DispatchObject df1 = Item(dropFields, 1);
        Assert.Equal("B", TextValue(Ok(Get(df1, "Name"))));
        Assert.Equal((short)9, Int16Value(Ok(Get(df1, "Type"))));

        // r-cat-1/nested-querydef call 18[0].1: missing column through a nested QueryDef reports Type = 0.
        QueryDefObject qBase = Recover<QueryDefObject>(Ok(Method(dbDrop, "CreateQueryDef", "QBaseOnly", "SELECT ID FROM T;")));
        QueryDefObject qNested = Recover<QueryDefObject>(Ok(Method(dbDrop, "CreateQueryDef", "QNestedMissing", "SELECT B FROM QBaseOnly;")));
        DispatchObject nestedFields = Recover<DispatchObject>(Ok(Get(qNested, "Fields")));
        Assert.Equal((short)1, Int16Value(Ok(Get(nestedFields, "Count"))));
        Assert.Equal((short)0, Int16Value(Ok(Get(Item(nestedFields, 0), "Type"))));
        Ok(Method(qNested, "Close"));
        Ok(Method(qBase, "Close"));
        Ok(Method(qDep, "Close"));

        // 2. r-cat-1/select-star calls 6-47: QueryDef.Fields initialized before OpenRecordset preserves its pre-open
        // column snapshot across OpenRecordset and ALTER TABLE ADD/DROP COLUMN, while OpenRecordset reflects live schema.
        DatabaseObject dbStar = OpenDao(Cat1QueriesAccdb, readOnly: false);
        QueryDefObject qStar = Recover<QueryDefObject>(Ok(Method(dbStar, "CreateQueryDef", "QStar", "SELECT * FROM T;")));
        DispatchObject fBefore = Recover<DispatchObject>(Ok(Get(qStar, "Fields")));
        Assert.Equal((short)4, Int16Value(Ok(Get(fBefore, "Count"))));
        SelectRecordsetObject rsStar = Recover<SelectRecordsetObject>(Ok(Method(qStar, "OpenRecordset", 4)));
        Ok(Method(rsStar, "Close"));

        Ok(Method(dbStar, "Execute", "ALTER TABLE T ADD COLUMN E TEXT(5)"));
        DispatchObject fAfterAdd = Recover<DispatchObject>(Ok(Get(qStar, "Fields")));
        Assert.Equal((short)4, Int16Value(Ok(Get(fAfterAdd, "Count"))));
        SelectRecordsetObject rsAfterAdd = Recover<SelectRecordsetObject>(Ok(Method(qStar, "OpenRecordset", 4)));
        Assert.Equal((short)5, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(rsAfterAdd, "Fields"))), "Count"))));
        Ok(Method(rsAfterAdd, "Close"));

        DispatchObject qdefsStar = Recover<DispatchObject>(Ok(Get(dbStar, "QueryDefs")));
        QueryDefObject qStarRebound = Recover<QueryDefObject>(Ok(Get(qdefsStar, "Item", "QStar")));
        Assert.Equal((short)4, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(qStarRebound, "Fields"))), "Count"))));

        Ok(Method(dbStar, "Execute", "ALTER TABLE T DROP COLUMN C"));
        DispatchObject fAfterDrop = Recover<DispatchObject>(Ok(Get(qStar, "Fields")));
        Assert.Equal((short)4, Int16Value(Ok(Get(fAfterDrop, "Count"))));
        DispatchObject fDroppedC = Item(fAfterDrop, 3);
        Assert.Equal("C", TextValue(Ok(Get(fDroppedC, "Name"))));
        Assert.Equal((short)7, Int16Value(Ok(Get(fDroppedC, "Type"))));
        // Gate 4 Finding #1 regression guard: reading DataUpdatable on cached ordinal 3 stays in-bounds after DROP COLUMN C shrinks live Plan().
        Assert.True(BoolValue(Ok(Get(fDroppedC, "DataUpdatable"))));
        SelectRecordsetObject rsAfterDrop = Recover<SelectRecordsetObject>(Ok(Method(qStar, "OpenRecordset", 4)));
        DispatchObject rsAfterDropFields = Recover<DispatchObject>(Ok(Get(rsAfterDrop, "Fields")));
        Assert.Equal((short)4, Int16Value(Ok(Get(rsAfterDropFields, "Count"))));
        Assert.Equal("E", TextValue(Ok(Get(Item(rsAfterDropFields, 3), "Name"))));
        Ok(Method(rsAfterDrop, "Close"));

        // r-q120-dao-field-info-and-querydef-fields/qdf-lifecycle-*: QueryDef.Fields lazily materializes after OpenRecordset/Close.
        QueryDefObject qAfterOnly = Recover<QueryDefObject>(Ok(Method(dbStar, "CreateQueryDef", "QAfterOnly", "SELECT ID FROM T;")));
        SelectRecordsetObject rsAfterOnly = Recover<SelectRecordsetObject>(Ok(Method(qAfterOnly, "OpenRecordset", 4)));
        Ok(Method(rsAfterOnly, "Close"));
        DispatchObject fAfterOnly = Recover<DispatchObject>(Ok(Get(qAfterOnly, "Fields")));
        Assert.Equal((short)1, Int16Value(Ok(Get(fAfterOnly, "Count"))));
        Assert.Equal("ID", TextValue(Ok(Get(Item(fAfterOnly, 0), "Name"))));
    }

    [Fact]
    public void TableDefs_enumerate_in_database_collation_order()
    {
        // r-cat-1/names 143[6..8]: accented table names sort with "Tä" < "Tbl" < "Té" in database collation order
        // (whereas OrdinalIgnoreCase placed "Tbl" before "Tä").
        DatabaseObject db = OpenDao(Cat1EmptyAccdb, readOnly: false);
        Ok(Method(db, "Execute", "CREATE TABLE [Té] (ID LONG)"));
        Ok(Method(db, "Execute", "CREATE TABLE [Tbl] (ID LONG)"));
        Ok(Method(db, "Execute", "CREATE TABLE [Tä] (ID LONG)"));

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tds, "Refresh"));
        short count = Int16Value(Ok(Get(tds, "Count")));
        var names = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            DispatchObject td = Item(tds, i);
            names.Add(TextValue(Ok(Get(td, "Name"))));
        }
        int iAe = names.IndexOf("Tä");
        int iTbl = names.IndexOf("Tbl");
        int iE = names.IndexOf("Té");
        Assert.True(iAe >= 0 && iTbl > iAe && iE > iTbl, $"Expected Tä < Tbl < Té, got order: {string.Join(", ", names)}");
    }

    [Fact]
    public void NewIndex_Clustered_and_DefinitionField_Size_put_match_oracle()
    {
        // r-cat-1b/index-dao-create-flags #48: draft NewIndex accepts Clustered put; appended Index rejects Clustered put with 3268.
        DatabaseObject dbIx = OpenDao(Cat1bIndexAccdb, readOnly: false);
        DispatchObject tdsIx = Recover<DispatchObject>(Ok(Get(dbIx, "TableDefs")));
        DispatchObject tdT = Item(tdsIx, "T");
        DispatchObject draftIx = Recover<DispatchObject>(Ok(Method(tdT, "CreateIndex", "ixCluster")));
        Ok(Put(draftIx, "Clustered", true));
        Assert.True(BoolValue(Ok(Get(draftIx, "Clustered"))));
        DispatchObject ixs = Recover<DispatchObject>(Ok(Get(tdT, "Indexes")));
        DispatchObject existingIx = Item(ixs, 0);
        Assert.False(BoolValue(Ok(Get(existingIx, "Clustered"))));
        AssertDaoError(Put(existingIx, "Clustered", true), 3268, "DAO.Index", errorInfo: false);

        // r-q-cursor-dao/draft-setters-after-attach-txn #19-23: Field.Size put on attached TableDef field fails 3219 without IErrorInfo.
        DatabaseObject dbDef = OpenDao(QCursorDaoAccdb, readOnly: false);
        Ok(Method(dbDef, "Execute", "CREATE TABLE Sa (A LONG, B TEXT(10))"));
        DispatchObject tdsDef = Recover<DispatchObject>(Ok(Get(dbDef, "TableDefs")));
        Ok(Method(tdsDef, "Refresh"));
        DispatchObject tdSa = Item(tdsDef, "Sa");
        DispatchObject tdFields = Recover<DispatchObject>(Ok(Get(tdSa, "Fields")));
        DispatchObject fB = Item(tdFields, "B");
        AssertDaoError(Put(fB, "Size", 20), 3219, "DAO.Field", errorInfo: false, "Invalid operation.");
        Assert.Equal(10, Int32Value(Ok(Get(fB, "Size"))));
    }

    [Fact]
    public void Join_dynaset_AddNew_discards_failed_Update_and_depth1_single_table_select_Clone_works()
    {
        // 1. r-cursor-1b/option-join-addnew-delete #76-#86: AddNew after failed join Update discards old buffer cleanly.
        DatabaseObject dbJoin = OpenDao(Cursor1bJoinAccdb, readOnly: false);
        SelectRecordsetObject rsJoin = Recover<SelectRecordsetObject>(Ok(Method(
            dbJoin,
            "OpenRecordset",
            "SELECT P2.ID AS PID, P2.N AS PN, C2.ID AS CID, C2.V AS CV FROM P2 INNER JOIN C2 ON P2.ID = C2.PID ORDER BY C2.ID",
            2,
            16)));
        DispatchObject jFlds = Recover<DispatchObject>(Ok(Get(rsJoin, "Fields")));
        DispatchObject jPid = Item(jFlds, "PID");
        DispatchObject jPn = Item(jFlds, "PN");
        DispatchObject jCid = Item(jFlds, "CID");
        DispatchObject jCv = Item(jFlds, "CV");

        Ok(Method(rsJoin, "AddNew"));
        Ok(Put(jPid, "Value", 3));
        Ok(Put(jPn, "Value", 30));
        Ok(Method(rsJoin, "Update"));

        Ok(Method(rsJoin, "AddNew"));
        Ok(Put(jPid, "Value", 3));
        Ok(Put(jPn, "Value", 30));
        AssertDaoError(Method(rsJoin, "Update"), 3022, "DAO.Recordset", errorInfo: false);
        Ok(Method(rsJoin, "AddNew"));
        Ok(Put(jCid, "Value", 10));
        Ok(Put(jCv, "Value", "n"));
        Ok(Method(rsJoin, "Update"));
        Ok(Method(rsJoin, "Close"));

        // 2. r-def-cursor-dao/delete-by-other-cursor-current-row #122-#161: single-table SELECT dynaset Clone at depth 1.
        DBEngineObject eng = OpenEngine();
        DatabaseObject dbClone = OpenDao(DefCursorDaoAccdb, readOnly: false);
        Ok(Method(eng, "BeginTrans"));
        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(dbClone, "OpenRecordset", "SELECT ID, N FROM T ORDER BY ID", 2)));
        Ok(Method(rs, "MoveFirst"));
        Ok(Method(rs, "Move", 2));
        DispatchObject dFlds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject dId = Item(dFlds, "ID");
        SelectRecordsetObject rc = Recover<SelectRecordsetObject>(Ok(Method(rs, "Clone")));
        Ok(Method(rc, "MoveFirst"));
        Ok(Method(rc, "Move", 2));
        Ok(Method(rc, "Delete"));
        Assert.False(BoolValue(Ok(Get(rs, "BOF"))));
        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(2, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
        AssertDaoError(Get(dId, "Value"), 3167, "DAO.Field", errorInfo: true, "Record is deleted.");
        Assert.Equal(7, Int32Value(Ok(Get(rs, "RecordCount"))));
        Ok(Method(rs, "MoveNext"));
        Assert.Equal(4, Int32Value(Ok(Get(dId, "Value"))));
        Ok(Method(rs, "MovePrevious"));
        Assert.Equal(2, Int32Value(Ok(Get(dId, "Value"))));
        Ok(Method(rs, "MovePrevious"));
        Assert.Equal(1, Int32Value(Ok(Get(dId, "Value"))));
        Ok(Method(rs, "Edit"));
        Ok(Method(rs, "CancelUpdate"));
        Ok(Method(rs, "Requery"));
        Assert.Equal(1, Int32Value(Ok(Get(rs, "RecordCount"))));
        Ok(Method(rc, "Close"));
        Ok(Method(rs, "Close"));
        Ok(Method(eng, "Rollback"));
    }

    [Fact]
    public void TableDefs_NFD_lookup_fails_3265_and_crosstab_QueryDef_SQL_put_reports_zero_Parameters()
    {
        // 1. r-cat-1/names #150 vs r-dao-1-err-1/coll-name-variants #13:
        // TableDefs.Item("Te\u0301") (NFD) fails 3265 from DAO.TableDefs while TableDefs.Item("T\u00e9") (NFC) succeeds,
        // and TableDef.Fields.Item("Cafe\u0301") (NFD) continues to compose NFC and return "Café".
        DatabaseObject dbNames = OpenDao(Cat1EmptyAccdb, readOnly: false);
        Ok(Method(dbNames, "Execute", "CREATE TABLE [T\u00e9] ([Caf\u00e9] LONG)"));
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(dbNames, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        AssertDaoError(Get(tdfs, "Item", "Te\u0301"), 3265, "DAO.TableDefs", errorInfo: false);
        DispatchObject td = Item(tdfs, "T\u00e9");
        DispatchObject tdFields = Recover<DispatchObject>(Ok(Get(td, "Fields")));
        DispatchObject cafe = Item(tdFields, "Cafe\u0301");
        Assert.Equal("Caf\u00e9", TextValue(Ok(Get(cafe, "Name"))));
        Ok(Method(dbNames, "Close"));

        // 2. r-cat-1b/qd-sql-change-type-tracking #45, #50 and r-sql-13b/pivot-parameter-positions #142:
        // Crosstab after QueryDef.SQL put reports Parameters.Count == 0 and exposes QueryDef.Fields;
        // unresolved field in Crosstab fails Parameters.Count with DAO 3070 (does not infer implicit parameters).
        DatabaseObject dbQd = OpenDao(Cat1bIndexAccdb, readOnly: false);
        DispatchObject qd = Recover<DispatchObject>(Ok(Method(dbQd, "CreateQueryDef", "QRet", "SELECT ID FROM T;")));
        Ok(Put(qd, "SQL", "TRANSFORM Sum(B) AS SB SELECT A FROM T GROUP BY A PIVOT ID;"));
        DispatchObject qdParams = Recover<DispatchObject>(Ok(Get(qd, "Parameters")));
        Assert.Equal((short)0, Int16Value(Ok(Get(qdParams, "Count"))));
        DispatchObject xtabFields = Recover<DispatchObject>(Ok(Get(qd, "Fields")));
        Assert.Equal((short)5, Int16Value(Ok(Get(xtabFields, "Count"))));

        Ok(Put(qd, "SQL", "TRANSFORM Sum(MissingCol) AS SM SELECT A FROM T GROUP BY A PIVOT ID;"));
        AssertDaoError(Get(qdParams, "Count"), 3070, "DAO.Parameters", errorInfo: false);
        Ok(Method(dbQd, "Close"));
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

    private DatabaseObject OpenDao(string sha256, bool readOnly)
    {
        string path = CopyFixture(sha256, ".accdb");
        DBEngineObject eng = OpenEngine();
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, readOnly)));
        _databases.Add(db);
        return db;
    }

    private string CopyFixture(string sha256, string extension)
    {
        string dst = Path.Combine(Path.GetTempPath(), $"calcdb_w35_{Guid.NewGuid():N}{extension}");
        File.WriteAllBytes(dst, ArtifactStore.ForRepository(RepoRoot()).ReadAll(sha256));
        _files.Add(dst);
        return dst;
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

    private static void AssertQi(ComObject obj, Guid iid, int expectedHr)
    {
        nint outPtr = 0;
        int hr = obj.QueryInterface(iid, &outPtr);
        Assert.Equal(expectedHr, hr);
        if (hr == HResults.S_OK && outPtr != 0)
        {
            Marshal.Release(outPtr);
        }
    }

    private T Recover<T>(CallResult r) where T : ComObject
    {
        Assert.True(r.HasScalar && (VarType)r.Scalar.Vt == VarType.Dispatch, r.Failure?.Description);
        T obj = ComObject.Recover<T>(r.Scalar.Pointer);
        _held.Add(r.Scalar.Pointer);
        return obj;
    }

    private static CallResult Ok(CallResult r)
    {
        Assert.True(r.Failure is null, $"Unexpected failure {r.Failure?.Kind} {r.Failure?.Number}: {r.Failure?.Description}");
        return r;
    }

    private CallResult Get(DispatchObject obj, string name, params object?[] args) => Invoke(obj, name, InvokeKind.PropertyGet, args);

    private CallResult Put(DispatchObject obj, string name, object? value) => Invoke(obj, name, InvokeKind.PropertyPut, value);

    private CallResult Method(DispatchObject obj, string name, params object?[] args) => Invoke(obj, name, InvokeKind.Method, args);

    private DispatchObject Item(DispatchObject collection, object index) => Recover<DispatchObject>(Ok(Get(collection, "Item", index)));

    private CallResult Invoke(DispatchObject obj, string name, InvokeKind kind, params object?[] args)
    {
        MemberDecl decl = obj.Declaration.Member(name, kind);
        nint[] native = new nint[Math.Max(args.Length, decl.Parameters.Count)];
        for (int i = 0; i < args.Length; i++)
        {
            native[i] = AllocArg(args[i]);
        }
        return obj.Run(decl, native);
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
            case string s:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(s);
                break;
            case ComObject obj:
                nint disp;
                Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &disp));
                _held.Add(disp);
                cell->Vt = (ushort)VarType.Dispatch;
                cell->Pointer = disp;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(value));
        }
        return (nint)cell;
    }

    private static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short val = unchecked((short)v.Int64);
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

    private static bool BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        bool val = (short)v.Int64 != 0;
        result.ReleaseUntaken();
        return val;
    }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Bstrs.Chars(v.Pointer).ToString();
        result.ReleaseUntaken();
        return text;
    }

    private static void AssertNotModelled(CallResult result, string expectedName)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.NotModelled, result.Failure!.Kind);
        Assert.StartsWith(expectedName + ":", result.Failure.Description);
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
