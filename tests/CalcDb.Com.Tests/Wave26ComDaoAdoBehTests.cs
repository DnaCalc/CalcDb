using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Sql;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 26 Slot 1 behavioral parity tests covering:
/// 1) Wave 25 lower-layer COM wiring (<c>SavedSelectSql</c>, <c>Flags &amp; 0x10000000</c> gate removal, <c>ansi92Like: true</c>),
/// 2) Pure-COM DAO fixes in <c>r-q15-ddl-open</c>, <c>r-fix-cursor-dao</c>, <c>r-q2-cat-txn-lock</c>, <c>r-cat-1b</c>, and <c>r-fix-wire-ado</c>,
/// 3) Honest refusal assertions for remaining unowned lower-layer stops.
/// </summary>
public sealed unsafe class Wave26ComDaoAdoBehTests : IDisposable
{
    private const string Cat1AccdbEmpty = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string Cat1AccdbQueries = "d53c7ee6e0f16c69107e0be625e15f985312a22f5c03c74b05cb7f6744550b01";
    private const string Cat1bBaseAccdb = "c875186a30d15756bfd03332da860ad60a9f6e14c470d0cf585e5617d8ae08a3";
    private const string Err1bAccdbBase = "33192b8c7ea72f4d74393996eedd0b157654218c623c63c99de672149b49e5ed";
    private const string Cursor1bMainAccdb = "47f8fa36bfcd0df6185061dc39e47fd46cdac20f372942f9a8ff3a177a8bfbf6";
    private const string DefCursorMainAccdb = "e6c0d23cc00a646991cc7c6cabd74305f2bc15ce8267745527e686ac13dd8dc0";
    private const string WireBlankAccdb = "6ac3ae9f64871e1a452e80f3164207d81c15619222251c524c527783c76090ef";
    private const string LockAccdb = "1e3aea374a49fc3e9d66270f0cacae0ecc6b6d926112607d59e88f182560912c";
    private const string Sort3bLgAccdb = "a9f42cfc94a8907aaa00c139401d8f1a6b5e0619e284de100e3dbbfd9610e629";

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA02_6000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly HostBinding _adoBinding = new(unchecked((uint)(0xAD02_6000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<AdoConnectionObject> _adoConnections = [];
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
        for (int i = _adoConnections.Count - 1; i >= 0; i--)
        {
            _ = Method(_adoConnections[i], "Close");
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
    public void Wave25_nested_querydef_and_flags_gate_removal_match_oracle()
    {
        // Replays r-cat-1/nested-querydef (#6..#26) and r-cat-1b/rename-query-dependent-query (#4..#10):
        // ComSqlDatabase.SavedSelectSql exposes DAO-created queries without requiring Flags & 0x10000000,
        // QueryDef.Plan() invalidates on SqlSchemaGeneration changes, and unresolved QueryDef.Fields stay inspectable.
        DatabaseObject db = OpenDao(Cat1AccdbQueries, readOnly: false);
        DefinitionCollection qdfs = Recover<DefinitionCollection>(Ok(Get(db, "QueryDefs")));
        QueryDefObject qb = Recover<QueryDefObject>(Ok(Get(qdfs, "Item", "QBase")));
        QueryDefObject qn = Recover<QueryDefObject>(Ok(Get(qdfs, "Item", "QNested")));

        SelectRecordsetObject rs1 = Recover<SelectRecordsetObject>(Ok(Method(qn, "OpenRecordset", 4)));
        List<int?> values = [];
        while (!BoolValue(Ok(Get(rs1, "EOF"))))
        {
            CallResult fv = FieldValue(rs1, "B");
            VarType vt = ResultVarType(fv);
            values.Add(vt == VarType.Null ? null : Int32Value(fv));
            if (vt == VarType.Null)
            {
                fv.ReleaseUntaken();
            }
            Ok(Method(rs1, "MoveNext"));
        }
        Assert.Equal([10, 20, null, 40], values);
        Ok(Method(rs1, "Close"));

        // Rewrite QBase to drop column B -> QNested.OpenRecordset fails 3061, and QNested.Fields exposes ("B", Type=0).
        Ok(Put(qb, "SQL", "SELECT ID FROM T;"));
        AssertDaoError(Method(qn, "OpenRecordset", 4), 3061, "DAO.Database", errorInfo: false, "Too few parameters. Expected 1.");
        DispatchObject qnFields = Recover<DispatchObject>(Ok(Get(qn, "Fields")));
        Assert.Equal(1, Int16Value(Ok(Get(qnFields, "Count"))));
        DispatchObject bField = Item(qnFields, 0);
        Assert.Equal("B", TextValue(Ok(Get(bField, "Name"))));
        Assert.Equal(0, Int16Value(Ok(Get(bField, "Type"))));

        // Re-fetching from QueryDefs still resolves dynamically against QBase; restoring B succeeds again.
        QueryDefObject qn2 = Recover<QueryDefObject>(Ok(Get(qdfs, "Item", "QNested")));
        AssertDaoError(Method(qn2, "OpenRecordset", 4), 3061, "DAO.Database", errorInfo: false, "Too few parameters. Expected 1.");
        Ok(Put(qb, "SQL", "SELECT ID, B FROM T;"));
        SelectRecordsetObject rs2 = Recover<SelectRecordsetObject>(Ok(Method(qn2, "OpenRecordset", 4)));
        Assert.False(BoolValue(Ok(Get(rs2, "EOF"))));
        Assert.Equal(10, Int32Value(Ok(FieldValue(rs2, "B"))));
        Ok(Method(rs2, "Close"));
        Ok(Method(db, "Close"));

        // r-cat-1b/rename-query-dependent-query (#4..#27): DAO CreateQueryDef (Flags=0) nested query expands cleanly;
        // renaming QBase -> QBase2 succeeds without rewriting QNest, so opening QNest fails 3078 (DAO.Database).
        DatabaseObject dbRename = OpenDao(Cat1bBaseAccdb, readOnly: false);
        QueryDefObject qBase = Recover<QueryDefObject>(Ok(Method(dbRename, "CreateQueryDef", "QBase", "SELECT ID, B FROM T;")));
        QueryDefObject qNest = Recover<QueryDefObject>(Ok(Method(dbRename, "CreateQueryDef", "QNest", "SELECT B FROM QBase;")));
        SelectRecordsetObject rn0 = Recover<SelectRecordsetObject>(Ok(Method(dbRename, "OpenRecordset", "SELECT * FROM QNest", 4)));
        Assert.Equal(1, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(rn0, "Fields"))), "Count"))));
        Assert.Equal(10, Int32Value(Ok(FieldValue(rn0, "B"))));
        Ok(Method(rn0, "Close"));
        Ok(Put(qBase, "Name", "QBase2"));
        Assert.Equal("QBase2", TextValue(Ok(Get(qBase, "Name"))));
        Assert.Equal("SELECT B\r\nFROM QBase;\r\n", TextValue(Ok(Get(qNest, "SQL"))));
        CallResult brokenNest = Method(dbRename, "OpenRecordset", "SELECT * FROM QNest", 4);
        Assert.NotNull(brokenNest.Failure);
        Assert.Equal(FailureKind.Dao, brokenNest.Failure!.Kind);
        Assert.Equal(3078, brokenNest.Failure.Number);
        Assert.Equal("DAO.Database", brokenNest.Failure.Source);
    }

    [Fact]
    public void Wave25_ado_ansi92_like_and_dao_saved_query_expansion_match_oracle()
    {
        // Replays r-cat-1/wildcard-mode (#13..#28) and r-sort-3b/lg-ado-like (#20..#41):
        // ADO sees DAO-created queries (no 0x10000000 gate) and evaluates LIKE using ANSI-92 % / _ wildcards.
        AdoConnectionObject cnWild = OpenAdo(Cat1AccdbQueries, mode: 1);
        AdoRecordsetObject ars0 = Recover<AdoRecordsetObject>(Ok(Method(cnWild, "Execute", "SELECT ID FROM QLike89")));
        Assert.True(BoolValue(Ok(Get(ars0, "EOF"))));
        Ok(Method(ars0, "Close"));

        AdoRecordsetObject ars1 = Recover<AdoRecordsetObject>(Ok(Method(cnWild, "Execute", "SELECT ID FROM QLike92")));
        Assert.Equal([1, 2, 4], ReadIntColumn(ars1, 0));
        Ok(Method(ars1, "Close"));

        AdoRecordsetObject arsStar = Recover<AdoRecordsetObject>(Ok(Method(cnWild, "Execute", "SELECT ID FROM T WHERE A LIKE 'a*' ORDER BY ID")));
        Assert.True(BoolValue(Ok(Get(arsStar, "EOF"))));
        Ok(Method(arsStar, "Close"));

        AdoRecordsetObject arsPct = Recover<AdoRecordsetObject>(Ok(Method(cnWild, "Execute", "SELECT ID FROM T WHERE A LIKE 'a%' ORDER BY ID")));
        Assert.Equal([1, 2, 4], ReadIntColumn(arsPct, 0));
        Ok(Method(arsPct, "Close"));

        // r-sort-3b/lg-ado-like (#20..#30): ANSI-92 '%' and '_' on lg.accdb.
        AdoConnectionObject cnLg = OpenAdo(Sort3bLgAccdb, mode: 1);
        AdoRecordsetObject lgPct = Recover<AdoRecordsetObject>(Ok(Method(cnLg, "Execute", "SELECT ID FROM T WHERE K LIKE 'a%' ORDER BY K, ID")));
        Assert.Equal([1, 2, 34, 32, 36, 35, 14, 15, 16], ReadIntColumn(lgPct, 0));
        Ok(Method(lgPct, "Close"));

        AdoRecordsetObject lgStar = Recover<AdoRecordsetObject>(Ok(Method(cnLg, "Execute", "SELECT ID FROM T WHERE K LIKE 'a*' ORDER BY K, ID")));
        Assert.True(BoolValue(Ok(Get(lgStar, "EOF"))));
        Ok(Method(lgStar, "Close"));

        AdoRecordsetObject lgUnder = Recover<AdoRecordsetObject>(Ok(Method(cnLg, "Execute", "SELECT ID FROM T WHERE K LIKE 'a_' ORDER BY K, ID")));
        Assert.Equal([32, 36, 14], ReadIntColumn(lgUnder, 0));
        Ok(Method(lgUnder, "Close"));
    }

    [Fact]
    public void Dao_tabledef_append_empty_name_precedence_and_dates_match_r_q15_ddl_open()
    {
        // Replays r-q15-ddl-open/empty-name-append (#5..#16), refusal-precedence (#5..#27),
        // and date-create-vs-append (#8..#31).
        DatabaseObject db = OpenDao(Cat1AccdbEmpty, readOnly: false);
        DefinitionCollection tds = Recover<DefinitionCollection>(Ok(Get(db, "TableDefs")));
        int initialCount = Int16Value(Ok(Get(tds, "Count")));

        // 1. Empty name with field defined -> 3125 DAO.TableDefs without IErrorInfo (#13).
        NewTableDefObject tdEmpty = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "")));
        Assert.Equal("", TextValue(Ok(Get(tdEmpty, "Name"))));
        DispatchObject fEmpty = Recover<DispatchObject>(Ok(Method(tdEmpty, "CreateField", "n", 4)));
        Ok(Method(Recover<DispatchObject>(Ok(Get(tdEmpty, "Fields"))), "Append", fEmpty));
        AssertDaoError(Method(tds, "Append", tdEmpty), 3125, "DAO.TableDefs", errorInfo: false, DaoErrors.InvalidName(""));
        Ok(Method(tds, "Refresh"));
        Assert.Equal(initialCount, Int16Value(Ok(Get(tds, "Count"))));

        // 2. Refusal precedence: 0 fields fails 3264 before invalid names ("a.b", " lead") and duplicate names ("T").
        foreach (string badName in new[] { "a.b", "T", " lead" })
        {
            NewTableDefObject noFields = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", badName)));
            AssertDaoError(Method(tds, "Append", noFields), 3264, "DAO.TableDefs", errorInfo: false, DaoErrors.NoFieldDefined);
        }
        NewTableDefObject dotWithField = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "a.b")));
        DispatchObject fDot = Recover<DispatchObject>(Ok(Method(dotWithField, "CreateField", "n", 4)));
        Ok(Method(Recover<DispatchObject>(Ok(Get(dotWithField, "Fields"))), "Append", fDot));
        AssertDaoError(Method(tds, "Append", dotWithField), 3125, "DAO.TableDefs", errorInfo: false, DaoErrors.InvalidName("a.b"));

        // 3. DateCreated / LastUpdated: 3219 before Append (#9-#10), matching Append timestamp after Append (#25-#30).
        NewTableDefObject tdDated = Recover<NewTableDefObject>(Ok(Method(db, "CreateTableDef", "DatedT")));
        AssertDaoError(Get(tdDated, "DateCreated"), 3219, "DAO.TableDef", errorInfo: false, DaoErrors.InvalidOperation);
        AssertDaoError(Get(tdDated, "LastUpdated"), 3219, "DAO.TableDef", errorInfo: false, DaoErrors.InvalidOperation);
        Thread.Sleep(25);
        DispatchObject fDated = Recover<DispatchObject>(Ok(Method(tdDated, "CreateField", "n", 4)));
        Ok(Method(Recover<DispatchObject>(Ok(Get(tdDated, "Fields"))), "Append", fDated));
        Ok(Method(tds, "Append", tdDated));

        NativeVariant tdDc = GetDateScalar(Ok(Get(tdDated, "DateCreated")));
        NativeVariant tdLu = GetDateScalar(Ok(Get(tdDated, "LastUpdated")));
        Assert.Equal(tdDc.Int64, tdLu.Int64);
        Assert.NotEqual(0L, tdDc.Int64);

        Ok(Method(tds, "Refresh"));
        TableDefObject listed = Recover<TableDefObject>(Ok(Get(tds, "Item", "DatedT")));
        NativeVariant t2Dc = GetDateScalar(Ok(Get(listed, "DateCreated")));
        NativeVariant t2Lu = GetDateScalar(Ok(Get(listed, "LastUpdated")));
        Assert.Equal(tdDc.Int64, t2Dc.Int64);
        Assert.Equal(tdLu.Int64, t2Lu.Int64);
    }

    [Fact]
    public void Dao_tabledefs_delete_and_held_tabledef_after_sql_drop_match_r_fix_cursor_dao()
    {
        // Replays r-fix-cursor-dao/deleted-tabledef-held-calls (#5..#91).
        DatabaseObject db = OpenDao(Err1bAccdbBase, readOnly: false);
        Ok(Method(db, "Execute", "CREATE TABLE Tmp1 (A LONG)"));
        Ok(Method(db, "Execute", "CREATE TABLE Tmp2 (A LONG)"));

        DefinitionCollection tdfs = Recover<DefinitionCollection>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        TableDefObject t1 = Recover<TableDefObject>(Ok(Get(tdfs, "Item", "Tmp1")));
        TableDefObject t2 = Recover<TableDefObject>(Ok(Get(tdfs, "Item", "Tmp2")));

        Ok(Method(db, "Execute", "DROP TABLE Tmp1"));
        Assert.Empty(_eng!.Engine.Errors);

        // TableDefs.Delete("Tmp2") succeeds and immediately invalidates t2 (#15, #49..#74).
        Ok(Method(tdfs, "Delete", "Tmp2"));
        Assert.Empty(_eng.Engine.Errors);
        AssertDaoError(Get(t2, "Name"), 3420, "DAO.TableDef", errorInfo: false, DaoErrors.ObjectInvalid);
        AssertDaoError(Get(t2, "Fields"), 3420, "DAO.TableDef", errorInfo: false, DaoErrors.ObjectInvalid);
        AssertDaoError(Method(t2, "CreateIndex", "IxX"), 3420, "DAO.TableDef", errorInfo: false, DaoErrors.ObjectInvalid);
        AssertDaoError(Get(t2, "Indexes"), 3420, "DAO.TableDef", errorInfo: false, DaoErrors.ObjectInvalid);

        // Held t1 (dropped via SQL DROP TABLE) keeps Name, reports Fields.Count=0, creates index, fails 3078 (with Preceding 3011) on Append (#19..#47).
        Assert.Equal("Tmp1", TextValue(Ok(Get(t1, "Name"))));
        DispatchObject ft1 = Recover<DispatchObject>(Ok(Get(t1, "Fields")));
        Assert.Equal(0, Int16Value(Ok(Get(ft1, "Count"))));
        DispatchObject ixt1 = Recover<DispatchObject>(Ok(Method(t1, "CreateIndex", "IxX")));
        DispatchObject ixft1 = Recover<DispatchObject>(Ok(Method(ixt1, "CreateField", "A")));
        Ok(Method(Recover<DispatchObject>(Ok(Get(ixt1, "Fields"))), "Append", ixft1));
        DispatchObject tixt1 = Recover<DispatchObject>(Ok(Get(t1, "Indexes")));
        AssertDaoError(Method(tixt1, "Append", ixt1), 3078, "DAO.Indexes", errorInfo: false, SqlMessages.NoInputTable("Tmp1"));
        Assert.Equal(2, _eng.Engine.Errors.Count);
        Assert.Equal(3011, _eng.Engine.Errors[0].Number);
        Assert.Equal("DAO.Indexes", _eng.Engine.Errors[0].Source);
        Assert.Equal(3078, _eng.Engine.Errors[1].Number);
        Assert.Equal("DAO.Indexes", _eng.Engine.Errors[1].Source);

        // After Refresh(), held t1 and tixt1 fail 3420 from DAO.TableDef (#79..#89).
        Ok(Method(tdfs, "Refresh"));
        AssertDaoError(Method(tixt1, "Append", ixt1), 3420, "DAO.TableDef", errorInfo: false, DaoErrors.ObjectInvalid);
        AssertDaoError(Get(t1, "Name"), 3420, "DAO.TableDef", errorInfo: false, DaoErrors.ObjectInvalid);
    }

    [Fact]
    public void Dao_close_select_dynaset_opened_before_begintrans_fails_3246_without_aborting_txn()
    {
        // Replays r-q2-cat-txn-lock/txn-close-recordset-opened-before-level Variants 1..5 & 7 for SELECT dynasets and clones.
        string path = CopyFixture(LockAccdb, ".accdb");
        DBEngineObject eng = OpenEngine();
        WorkspaceObject ws = Recover<WorkspaceObject>(Ok(Method(eng, "CreateWorkspace", "rq2sel", "Admin", "")));
        Ok(DatabaseObject.Open(ws, path, exclusive: false, readOnly: false, out DatabaseObject? db));
        Assert.NotNull(db);
        _databases.Add(db!);

        SelectRecordsetObject rs1 = Recover<SelectRecordsetObject>(Ok(Method(db!, "OpenRecordset", "SELECT * FROM T WHERE ID = 21", 2)));
        Ok(Method(ws, "BeginTrans"));
        AssertDaoError(Method(rs1, "Close"), 3246, "DAO.Recordset", errorInfo: false, DaoErrors.NotSupportedInTransactions);
        Ok(Method(ws, "Rollback"));
        Ok(Method(rs1, "Close"));

        // Variant 2: edit + Update inside txn, Close fails 3246, Rollback still reverts edit cleanly.
        SelectRecordsetObject rs2 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T WHERE ID = 22", 2)));
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(rs2, "Edit"));
        Ok(PutField(rs2, "V", 7777));
        Ok(Method(rs2, "Update"));
        AssertDaoError(Method(rs2, "Close"), 3246, "DAO.Recordset", errorInfo: false, DaoErrors.NotSupportedInTransactions);
        Ok(Method(ws, "Rollback"));
        Ok(Method(rs2, "Close"));
        SelectRecordsetObject check2 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, V FROM T WHERE ID = 22", 4)));
        Assert.Equal(0, Int32Value(Ok(FieldValue(check2, "V"))));
        Ok(Method(check2, "Close"));

        // Variant 3/4/5/7: depth-0 Clone family -> Close inside txn fails 3246 without aborting txn.
        SelectRecordsetObject rs3 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T WHERE ID = 23", 2)));
        SelectRecordsetObject cl3 = Recover<SelectRecordsetObject>(Ok(Method(rs3, "Clone")));
        Ok(Method(ws, "BeginTrans"));
        AssertDaoError(Method(cl3, "Close"), 3246, "DAO.Recordset", errorInfo: false, DaoErrors.NotSupportedInTransactions);
        Ok(Method(ws, "Rollback"));
        Ok(Method(cl3, "Close"));
        Ok(Method(rs3, "Close"));
    }

    [Fact]
    public void Dao_querydefs_order_invalid_surrogate_param_and_move0_cancel_edit_match_records()
    {
        // 1. r-cat-1b/qd-create-invalid-sql (#10..#51): when QueryDefs is NOT fetched before CreateQueryDef,
        // first db.QueryDefs().Refresh() lists created queries alphabetically (QBadColumn before QBadTable).
        DatabaseObject dbOrder = OpenDao(Cat1bBaseAccdb, readOnly: false);
        Ok(Method(dbOrder, "CreateQueryDef", "QBadTable", "SELECT ID FROM NoSuchTable;"));
        Ok(Method(dbOrder, "CreateQueryDef", "QBadColumn", "SELECT NoSuchCol FROM T;"));
        DefinitionCollection ql1 = Recover<DefinitionCollection>(Ok(Get(dbOrder, "QueryDefs")));
        Ok(Method(ql1, "Refresh"));
        Assert.Equal(["QBadColumn", "QBadTable"], [TextValue(Ok(Get(Item(ql1, 0), "Name"))), TextValue(Ok(Get(Item(ql1, 1), "Name")))]);

        // Whereas if db.QueryDefs is fetched BEFORE CreateQueryDef, created queries append in creation order (r-dao-1-err-1/draft-querydef).
        DatabaseObject dbFetched = OpenDao(Cat1bBaseAccdb, readOnly: false);
        DefinitionCollection qFetched = Recover<DefinitionCollection>(Ok(Get(dbFetched, "QueryDefs")));
        Ok(Method(dbFetched, "CreateQueryDef", "QZFirst", "SELECT ID FROM T;"));
        Ok(Method(dbFetched, "CreateQueryDef", "QASecond", "SELECT ID FROM T;"));
        Ok(Method(qFetched, "Refresh"));
        Assert.Equal(["QZFirst", "QASecond"], [TextValue(Ok(Get(Item(qFetched, 0), "Name"))), TextValue(Ok(Get(Item(qFetched, 1), "Name")))]);

        // 2. r-fix-wire-ado/param-select-text-fresh:
        // (a) Text(255) (#103..#210): lone/reversed surrogates and odd-byte BSTRs open cleanly and return the parameter text.
        DatabaseObject dbParam = OpenDao(WireBlankAccdb, readOnly: false);
        foreach (string textSurrogate in new[] { "\uD800", "\uDC00", "\uDC00\uD800" })
        {
            QueryDefObject qt = Recover<QueryDefObject>(Ok(Method(dbParam, "CreateQueryDef", "", "PARAMETERS pV Text(255); SELECT pV AS V FROM One;")));
            DispatchObject pt = Item(Recover<DispatchObject>(Ok(Get(qt, "Parameters"))), "pV");
            Ok(Put(pt, "Value", textSurrogate));
            Assert.Equal(textSurrogate, TextValue(Ok(Get(pt, "Value"))));
            SelectRecordsetObject rst = Recover<SelectRecordsetObject>(Ok(Method(qt, "OpenRecordset", 4)));
            Assert.Equal(textSurrogate, TextValue(Ok(FieldValue(rst, "V"))));
            Ok(Method(rst, "Close"));
            Ok(Method(qt, "Close"));
        }
        (byte[] Bytes, string Expected)[] oddTextCases =
        [
            ([0x41], ""),
            ([0x41, 0x00, 0x42], "A"),
            ([0xFF, 0xFE, 0xFD], "\uFEFF"),
        ];
        foreach ((byte[] bytes, string expectedText) in oddTextCases)
        {
            QueryDefObject qOddText = Recover<QueryDefObject>(Ok(Method(dbParam, "CreateQueryDef", "", "PARAMETERS pV Text(255); SELECT pV AS V FROM One;")));
            DispatchObject pOddText = Item(Recover<DispatchObject>(Ok(Get(qOddText, "Parameters"))), "pV");
            PutRawBstr(pOddText, bytes);
            Assert.Equal(expectedText, TextValue(Ok(Get(pOddText, "Value"))));
            SelectRecordsetObject rsOddText = Recover<SelectRecordsetObject>(Ok(Method(qOddText, "OpenRecordset", 4)));
            Assert.Equal(expectedText, TextValue(Ok(FieldValue(rsOddText, "V"))));
            Ok(Method(rsOddText, "Close"));
            Ok(Method(qOddText, "Close"));
        }

        // (b) LongText (#276..#315): lone UTF-16 surrogates (0xD800 / 0xDC00) and odd-byte BSTR (0x41)
        // roundtrip Parameter.Value and fail 3061 ("Too few parameters. Expected 1.") at QueryDef.OpenRecordset(4),
        // including across an intervening schema-generation bump.
        foreach (string lone in new[] { "\uD800", "\uDC00" })
        {
            QueryDefObject q = Recover<QueryDefObject>(Ok(Method(dbParam, "CreateQueryDef", "", "PARAMETERS pV LongText; SELECT pV AS V FROM One;")));
            DispatchObject p = Item(Recover<DispatchObject>(Ok(Get(q, "Parameters"))), "pV");
            Ok(Put(p, "Value", lone));
            Assert.Equal(lone, TextValue(Ok(Get(p, "Value"))));
            AssertDaoError(Method(q, "OpenRecordset", 4), 3061, "DAO.Database", errorInfo: false, "Too few parameters. Expected 1.");
            Ok(Method(q, "Close"));
        }

        // Odd 1-byte BSTR (SysAllocStringByteLen("A", 1) -> 0x41, 1 byte): reads back "", fails 3061 at OpenRecordset(4) even after DDL re-plan.
        QueryDefObject qOdd = Recover<QueryDefObject>(Ok(Method(dbParam, "CreateQueryDef", "", "PARAMETERS pV LongText; SELECT pV AS V FROM One;")));
        DispatchObject pOdd = Item(Recover<DispatchObject>(Ok(Get(qOdd, "Parameters"))), "pV");
        PutRawBstr(pOdd, [0x41]);
        Assert.Equal("", TextValue(Ok(Get(pOdd, "Value"))));
        Ok(Method(dbParam, "Execute", "CREATE TABLE UnrelatedDdl (ID LONG)"));
        AssertDaoError(Method(qOdd, "OpenRecordset", 4), 3061, "DAO.Database", errorInfo: false, "Too few parameters. Expected 1.");
        Ok(Method(qOdd, "Close"));

        // 3. r-cursor-1b/edit-pending-ops (#175..#180): Move(0) during pending Edit succeeds and resets EditMode to 0.
        DatabaseObject dbCur = OpenDao(Cursor1bMainAccdb, readOnly: false);
        RecordsetObject rsMove = Recover<RecordsetObject>(Ok(Method(dbCur, "OpenRecordset", "F", 2)));
        Ok(Method(rsMove, "Edit"));
        Ok(PutField(rsMove, "N", 999));
        Ok(Method(rsMove, "Move", 0));
        Assert.Equal(0, Int16Value(Ok(Get(rsMove, "EditMode"))));
        Ok(Method(rsMove, "Close"));
    }

    [Fact]
    public void TableDef_attributes_and_field_ordinalposition_are_wired_with_negative_refusal()
    {
        // r-cat-1b/tabledef-attributes-put was enabled via Wave 36 SchemaWriter.SetTableAttributes (r-q57).
        // r-dao-1b/coll-fields-ordinalposition was enabled via Wave 37 SchemaWriter.SetFieldOrdinalPosition (r-q58).
        DatabaseObject dbCat = OpenDao(Cat1bBaseAccdb, readOnly: false);
        TableDefObject tdU = Recover<TableDefObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(dbCat, "TableDefs"))), "Item", "U")));
        Ok(Put(tdU, "Attributes", 1));
        Assert.Equal(1, Int32Value(Ok(Get(tdU, "Attributes"))));
        DispatchObject fId = FieldObj(tdU, "ID");
        Ok(Put(fId, "OrdinalPosition", 0));
        Assert.Equal((short)0, Int16Value(Ok(Get(fId, "OrdinalPosition"))));
        CallResult neg = Put(fId, "OrdinalPosition", -1);
        Assert.NotNull(neg.Failure);
        Assert.Equal(3219, neg.Failure!.Scode & 0xFFFF);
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

    private static NativeVariant GetDateScalar(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Date, (VarType)v.Vt);
        result.ReleaseUntaken();
        return v;
    }

    private List<int> ReadIntColumn(AdoRecordsetObject rs, int ordinal)
    {
        List<int> list = [];
        while (!BoolValue(Ok(Get(rs, "EOF"))))
        {
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            DispatchObject fld = Item(flds, ordinal);
            list.Add(Int32Value(Ok(Get(fld, "Value"))));
            Ok(Method(rs, "MoveNext"));
        }
        return list;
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

    private DatabaseObject OpenDao(string sha256, bool readOnly)
    {
        string path = CopyFixture(sha256, ".accdb");
        Ok(DatabaseObject.Open(OpenEngine().Engine.DefaultWorkspace, path, exclusive: false, readOnly: readOnly, out DatabaseObject? db));
        Assert.NotNull(db);
        _databases.Add(db!);
        return db!;
    }

    private AdoConnectionObject OpenAdo(string sha256, int? mode = null)
    {
        string path = CopyFixture(sha256, ".accdb");
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        AdoConnectionObject cn = ComObject.Recover<AdoConnectionObject>(ptr);
        if (mode is { } m)
        {
            Ok(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
            DispatchObject props = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
            Ok(Put(Item(props, "Data Source"), "Value", path));
            Ok(Put(cn, "Mode", m));
            Ok(Method(cn, "Open"));
        }
        else
        {
            Ok(Method(cn, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={path};"));
        }
        _adoConnections.Add(cn);
        return cn;
    }

    private string CopyFixture(string sha256, string extension)
    {
        string path = TempPath(extension);
        File.WriteAllBytes(path, ArtifactStore.ForRepository(RepoRoot()).ReadAll(sha256));
        return path;
    }

    private string TempPath(string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w26-{Guid.NewGuid():N}{extension}");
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

    private CallResult PutField(DispatchObject owner, string name, object? value) => Put(FieldObj(owner, name), "Value", value);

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
