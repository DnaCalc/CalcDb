using System.Runtime.InteropServices;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoParameterObject = CalcDb.Com.Ado.ParameterObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Com.Odbc;
using CalcDb.Com.OleDb;
using CalcDb.Foundation;
using CalcDb.Sql;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;
using static CalcDb.Com.Odbc.OdbcAbiConstants;
using CalcDb.Isam;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave W224B Track B verification tests for:
/// <list type="bullet">
/// <item><c>Perf-6</c> (<c>W-09</c>, <c>W-L5</c>, <c>W-L6</c>, <c>W-14</c>, <c>II-11 §§17–21</c>): on-demand 64 MiB
/// <see cref="SqlExecutionOptions"/> with <see cref="LazySqlTempStore"/> across ADO, OLE DB, and ODBC (0 temp files
/// created on resident queries; deterministic cleanup on spill/close/error).</item>
/// <item><c>Perf-7</c> (<c>II-11 §32</c>): live <see cref="PreparedPlanCache"/> across ADO <c>Command.Execute</c> /
/// <c>Recordset.Open</c>, OLE DB <c>ICommandPrepare</c>/<c>ICommand::Execute</c>, and ODBC <c>SQLPrepare</c>/<c>SQLExecute</c>
/// loops (&gt; 95% hit rate), transaction-depth bypass, and DDL invalidation (<c>CREATE INDEX</c>, <c>ALTER TABLE</c>, <c>DROP TABLE</c>).</item>
/// <item><c>Perf-4</c> (<c>W-09</c>, <c>II-12</c>): ADO <c>Recordset.GetRows</c> wired to <see cref="SelectCursor.ReadBatch"/>
/// with multi-type parity (including <c>Byte</c>, <c>Short</c>, <c>Long</c>, <c>Single</c>, <c>Double</c>, <c>Currency</c>,
/// <c>Date</c>, <c>Boolean</c>, <c>Text</c> with embedded NUL, <c>Null</c>, <c>Binary</c>, plus <c>Decimal</c>/<c>GUID</c>
/// fallback) and zero native variant leaks.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave224AdoOdbcPerf6Perf7Tests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion120 = 128;

    private static readonly OdbcFunctionTable OdbcApi = OdbcExports.GetFunctionTable();

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w224b-ado-odbc-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly EngineState _engine = new(new HostBinding(0xDA0_224B, Standalone: true, 0, 0, 0, 0, 0));
    private readonly HostBinding _adoBinding = new(0xAD0_224B, Standalone: true, 0, 0, 0, 0, 0);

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
                Bstrs.Free(v->Pointer);
            }
            else if ((v->Vt & (ushort)VarType.Array) != 0 && v->Pointer != 0)
            {
                using OwnedVariant cleanup = OwnedVariant.TakeArray(v->Pointer, VarTypes.Base((VarType)v->Vt));
            }
            NativeMemory.Free((void*)cell);
        }
        if (Directory.Exists(_dir))
        {
            try
            {
                Directory.Delete(_dir, recursive: true);
            }
            catch
            {
            }
        }
    }

    // --- Seed database creation (managed DAO, no NativeAOT required) ---

    private static nint TakeObjectPtr(CallResult result)
    {
        Assert.True(result.Failure is null, $"Expected object CallResult, got failure: {result.Failure}");
        if (result.HasScalar)
        {
            return result.Scalar.Pointer;
        }
        nint p = result.Value!.Pointer->Pointer;
        if (p != 0)
        {
            Marshal.AddRef(p);
        }
        result.Value.Dispose();
        return p;
    }

    private string CreateSeedDatabase(string fileName, Action<DatabaseObject> seed)
    {
        string path = Path.Combine(_dir, fileName);
        nint engPtr;
        Assert.Equal(0, DBEngineObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &engPtr));
        try
        {
            DBEngineObject eng = ComObject.Recover<DBEngineObject>(engPtr);
            CallResult created = Dispatch(eng, DaoTypes.DBEngine, "CreateDatabase", Arg(path), Arg(DbLangGeneral), Arg(DbVersion120));
            nint dbPtr = TakeObjectPtr(created);
            try
            {
                DatabaseObject db = ComObject.Recover<DatabaseObject>(dbPtr);
                seed(db);
                Assert.Null(Dispatch(db, DaoTypes.Database, "Close").Failure);
            }
            finally
            {
                Marshal.Release(dbPtr);
            }
        }
        finally
        {
            Marshal.Release(engPtr);
        }
        return path;
    }

    private void ExecDao(DatabaseObject db, string sql)
    {
        CallResult r = Dispatch(db, DaoTypes.Database, "Execute", Arg(sql), Arg(128));
        Assert.True(r.Failure is null, $"DAO Execute failed for '{sql}': {r.Failure}");
        r.ReleaseUntaken();
    }

    // --- Managed ADO helpers ---

    private AdoConnectionObject OpenAdoConnection(string dbPath, out nint connPtr)
    {
        nint localPtr = 0;
        Assert.Equal(0, AdoConnectionObject.Create(_adoBinding, 0, NativeRoute.IidIDispatch, &localPtr));
        connPtr = localPtr;
        _held.Add(connPtr);
        AdoConnectionObject conn = ComObject.Recover<AdoConnectionObject>(connPtr);
        string cs = $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={dbPath};";
        CallResult opened = Dispatch(conn, AdoTypes.Connection, "Open", Arg(cs), Arg(MissingValue), Arg(MissingValue), Arg(MissingValue));
        Assert.True(opened.Failure is null, $"ADO Connection.Open failed: {opened.Failure}");
        opened.ReleaseUntaken();
        return conn;
    }

    private AdoCommandObject CreateAdoCommand(nint connPtr, out nint cmdPtr)
    {
        nint localPtr = 0;
        Assert.Equal(0, AdoCommandObject.Create(_adoBinding, 0, NativeRoute.IidIDispatch, &localPtr));
        cmdPtr = localPtr;
        _held.Add(cmdPtr);
        AdoCommandObject cmd = ComObject.Recover<AdoCommandObject>(cmdPtr);
        CallResult setConn = PutRef(cmd, AdoTypes.Command, "ActiveConnection", ArgDispatch(connPtr));
        Assert.True(setConn.Failure is null, $"Command.ActiveConnection failed: {setConn.Failure}");
        setConn.ReleaseUntaken();
        return cmd;
    }

    private AdoRecordsetObject CreateAdoRecordset(out nint rsPtr)
    {
        nint localPtr = 0;
        Assert.Equal(0, AdoRecordsetObject.Create(_adoBinding, 0, NativeRoute.IidIDispatch, &localPtr));
        rsPtr = localPtr;
        _held.Add(rsPtr);
        return ComObject.Recover<AdoRecordsetObject>(rsPtr);
    }

    private sealed class MissingSentinel;
    private static readonly MissingSentinel MissingValue = new();

    private nint Arg(object? value)
    {
        if (value is null)
        {
            return 0;
        }
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case MissingSentinel:
                v->Vt = (ushort)VarType.Error;
                v->Int64 = unchecked((int)0x80020004);
                break;
            case DBNull:
                v->Vt = (ushort)VarType.Null;
                break;
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = (uint)i;
                break;
            case short s:
                v->Vt = (ushort)VarType.I2;
                v->Int64 = (ushort)s;
                break;
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? 0xFFFF : 0;
                break;
            case string text:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Bstrs.FromUnits(text.Length, text, static (dst, src) => src.AsSpan().CopyTo(dst));
                break;
            case byte[] bytes:
                {
                    nint psa = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
                    if (bytes.Length > 0)
                    {
                        bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, 0), bytes.Length));
                    }
                    v->Vt = (ushort)(VarType.Array | VarType.UI1);
                    v->Pointer = psa;
                    break;
                }
            default:
                NativeMemory.Free(v);
                throw new NotSupportedException($"Unsupported test arg type {value.GetType().Name}");
        }
        _cells.Add((nint)v);
        return (nint)v;
    }

    private nint ArgDispatch(nint dispPtr)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        v->Vt = (ushort)VarType.Dispatch;
        v->Pointer = dispPtr;
        _cells.Add((nint)v);
        return (nint)v;
    }

    private static CallResult Dispatch(DispatchObject target, InterfaceDecl decl, string name, params nint[] args) =>
        target.Run(decl.Member(name, InvokeKind.Method), args);

    private static CallResult GetProp(DispatchObject target, InterfaceDecl decl, string name, params nint[] args) =>
        target.Run(decl.Member(name, InvokeKind.PropertyGet), args);

    private static CallResult PutProp(DispatchObject target, InterfaceDecl decl, string name, nint value) =>
        target.Run(decl.Member(name, InvokeKind.PropertyPut), [value]);

    private static CallResult PutRef(DispatchObject target, InterfaceDecl decl, string name, nint value) =>
        target.Run(decl.Member(name, InvokeKind.PropertyPutRef), [value]);

    private static string ReadBstr(in NativeVariant v)
    {
        Assert.Equal((ushort)VarType.Bstr, v.Vt);
        return v.Pointer == 0 ? string.Empty : Bstrs.Chars(v.Pointer).ToString();
    }

    private static byte[] ReadByteArray(in NativeVariant v)
    {
        Assert.Equal((ushort)(VarType.Array | VarType.UI1), v.Vt);
        Assert.NotEqual(0, v.Pointer);
        (int lower, int count) = SafeArrays.Shape(v.Pointer)[0];
        var result = new byte[count];
        if (count > 0)
        {
            new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, lower), count).CopyTo(result);
        }
        return result;
    }

    // --- Perf-6 tests: On-demand 64 MiB spill options, 0 temp files on resident queries, clean spill teardown ---

    [Fact]
    public void Ado_Select_uses_64MiB_on_demand_spill_options_with_zero_temp_files_on_resident_query()
    {
        string dbPath = CreateSeedDatabase("ado-perf6.accdb", db =>
        {
            ExecDao(db, "CREATE TABLE T (ID LONG PRIMARY KEY, Name TEXT(40))");
            for (int i = 1; i <= 25; i++)
            {
                ExecDao(db, $"INSERT INTO T (ID, Name) VALUES ({i}, 'row-{i:D2}')");
            }
        });

        AdoConnectionObject conn = OpenAdoConnection(dbPath, out nint connPtr);
        AdoRecordsetObject rs = CreateAdoRecordset(out _);

        CallResult openRes = Dispatch(
            rs,
            AdoTypes.Recordset,
            "Open",
            Arg("SELECT ID, Name FROM T ORDER BY Name DESC"),
            ArgDispatch(connPtr),
            Arg(0), // adOpenForwardOnly
            Arg(1), // adLockReadOnly
            Arg(1)); // adCmdText
        Assert.True(openRes.Failure is null, $"Recordset.Open failed: {openRes.Failure}");
        openRes.ReleaseUntaken();

        SelectRowSource? src = rs.SelectSourceForDiagnostics;
        Assert.NotNull(src);
        Assert.True(src!.ExecutionOptions.OnDemandSpillOnly);
        Assert.NotNull(src.ExecutionOptions.Budget);
        Assert.Equal(SqlExecutionOptions.DefaultOnDemandBudgetBytes, src.ExecutionOptions.Budget!.OrdinaryLimitBytes);
        Assert.NotNull(src.LazyTempStore);
        Assert.False(src.LazyTempStore!.IsMaterialized);
        Assert.Empty(src.LazyTempStore.RegisteredFiles);

        CallResult rowsRes = Dispatch(rs, AdoTypes.Recordset, "GetRows", Arg(-1), Arg(MissingValue), Arg(MissingValue));
        Assert.True(rowsRes.Failure is null, $"GetRows failed: {rowsRes.Failure}");
        using (OwnedVariant grid = rowsRes.Value!)
        {
            (int Lower, int Count)[] shape = SafeArrays.Shape(grid.Pointer->Pointer);
            Assert.Equal(2, shape.Length);
            Assert.Equal(2, shape[0].Count);
            Assert.Equal(25, shape[1].Count);
        }
        Assert.False(src.LazyTempStore.IsMaterialized);

        Assert.Null(Dispatch(rs, AdoTypes.Recordset, "Close").Failure);
        Assert.Null(Dispatch(conn, AdoTypes.Connection, "Close").Failure);
    }

    [Fact]
    public void Ado_and_ComHost_temp_file_stores_spill_and_delete_all_files_cleanly_on_dispose()
    {
        string dbPath = CreateSeedDatabase("spill-cleanup.accdb", db =>
        {
            ExecDao(db, "CREATE TABLE BigSort (ID LONG PRIMARY KEY, Payload TEXT(200))");
            for (int i = 1; i <= 120; i++)
            {
                string payload = $"payload-{i:D4}-{new string((char)('a' + (i % 26)), 80)}";
                ExecDao(db, $"INSERT INTO BigSort (ID, Payload) VALUES ({i}, '{payload}')");
            }
        });

        AdoConnectionObject conn = OpenAdoConnection(dbPath, out _);
        AdoOpenSession session = conn.OpenSession!;

        string[] prefixes = ["calcdb-ado-spill-", "calcdb-com-spill-"];
        Func<SqlExecutionOptions>[] factories =
        [
            () => AdoSqlExecution.CreateOnDemandOptions(planCache: null, budgetBytes: 1024),
            () => ComHostSqlExecution.CreateOnDemandOptions(planCache: null, budgetBytes: 1024),
        ];

        for (int f = 0; f < factories.Length; f++)
        {
            string tempDir = Path.GetTempPath();
            HashSet<string> beforeFiles = new(Directory.GetFiles(tempDir, $"{prefixes[f]}*"), StringComparer.OrdinalIgnoreCase);

            using BoundSelect? plan = BoundSelect.Prepare("SELECT ID, Payload FROM BigSort ORDER BY Payload DESC", session.SqlWithViews, out SqlFailure? bindFail, ansi92Like: true);
            Assert.Null(bindFail);
            Assert.NotNull(plan);

            SqlExecutionOptions opts = factories[f]();
            Assert.True(opts.OnDemandSpillOnly);
            LazySqlTempStore lazyStore = Assert.IsType<LazySqlTempStore>(opts.TempStore);
            Assert.False(lazyStore.IsMaterialized);

            int rowCount = 0;
            string? prevPayload = null;
            bool materializedDuringQuery;
            IReadOnlyList<TempFileOwner> filesBeforeDispose;
            using (lazyStore)
            {
                using SelectCursor? cursor = SelectCursor.Open(plan!, session.Sql, ResultKind.Snapshot, null, opts, out SqlFailure? openFail);
                Assert.Null(openFail);
                Assert.NotNull(cursor);

                materializedDuringQuery = lazyStore.IsMaterialized;
                filesBeforeDispose = lazyStore.RegisteredFiles;

                MoveOutcome mv = cursor!.MoveFirst();
                while (mv == MoveOutcome.Moved)
                {
                    Assert.True(cursor.Read(1, out NativeVariant v, out SqlFailure? readFail));
                    Assert.Null(readFail);
                    string cur = ReadBstr(in v);
                    if (prevPayload is not null)
                    {
                        Assert.True(string.CompareOrdinal(prevPayload, cur) >= 0);
                    }
                    prevPayload = cur;
                    rowCount++;
                    mv = cursor.MoveNext();
                }
            }

            Assert.Equal(120, rowCount);
            Assert.True(materializedDuringQuery);
            Assert.NotEmpty(filesBeforeDispose);
            foreach (TempFileOwner owner in filesBeforeDispose)
            {
                Assert.Equal(TempFileState.Deleted, owner.State);
            }

            string[] afterFiles = Directory.GetFiles(tempDir, $"{prefixes[f]}*");
            foreach (string path in afterFiles)
            {
                Assert.Contains(path, beforeFiles);
            }
        }

        Assert.Null(Dispatch(conn, AdoTypes.Connection, "Close").Failure);
    }

    // --- Perf-7 tests: PreparedPlanCache live across ADO, OLE DB & ODBC + transaction bypass + DDL invalidation ---

    [Fact]
    public void Ado_parameterized_command_execute_and_recordset_open_hit_PreparedPlanCache_and_invalidate_on_DDL()
    {
        string dbPath = CreateSeedDatabase("ado-perf7.accdb", db =>
        {
            ExecDao(db, "CREATE TABLE Items (ID LONG PRIMARY KEY, Val LONG, Name TEXT(40))");
            ExecDao(db, "CREATE TABLE TempDrop (K LONG PRIMARY KEY)");
            for (int i = 1; i <= 60; i++)
            {
                ExecDao(db, $"INSERT INTO Items (ID, Val, Name) VALUES ({i}, {i * 10}, 'item-{i:D3}')");
            }
        });

        AdoConnectionObject conn = OpenAdoConnection(dbPath, out nint connPtr);
        AdoOpenSession session = conn.OpenSession!;
        PreparedPlanCache cache = session.PlanCache;
        Assert.Equal(0, cache.Hits);
        Assert.Equal(0, cache.Misses);

        // 1. Repeated parameterized Command.Execute loop (50 iterations -> 1 miss, 49 hits = 98% > 95%)
        AdoCommandObject cmd = CreateAdoCommand(connPtr, out _);
        Assert.Null(PutProp(cmd, AdoTypes.Command, "CommandType", Arg(1)).Failure); // adCmdText
        Assert.Null(PutProp(cmd, AdoTypes.Command, "CommandText", Arg("SELECT ID, Name FROM Items WHERE ID = ?")).Failure);
        Assert.Null(PutProp(cmd, AdoTypes.Command, "Prepared", Arg(true)).Failure);

        CallResult createParam = Dispatch(cmd, AdoTypes.Command, "CreateParameter", Arg("pId"), Arg(3), Arg(1), Arg(4), Arg(1));
        nint paramPtr = TakeObjectPtr(createParam);
        _held.Add(paramPtr);
        AdoParameterObject param = ComObject.Recover<AdoParameterObject>(paramPtr);

        CallResult paramsProp = GetProp(cmd, AdoTypes.Command, "Parameters");
        nint paramsPtr = TakeObjectPtr(paramsProp);
        _held.Add(paramsPtr);
        DispatchObject paramsObj = ComObject.Recover<DispatchObject>(paramsPtr);
        Assert.Null(Dispatch(paramsObj, AdoTypes.Parameters, "Append", ArgDispatch(paramPtr)).Failure);

        const int cmdIterations = 50;
        for (int i = 1; i <= cmdIterations; i++)
        {
            Assert.Null(PutProp(param, AdoTypes.Parameter, "Value", Arg(i)).Failure);
            CallResult execRes = Dispatch(cmd, AdoTypes.Command, "Execute", Arg(MissingValue), Arg(MissingValue), Arg(1));
            nint rsPtr = TakeObjectPtr(execRes);
            try
            {
                AdoRecordsetObject rs = ComObject.Recover<AdoRecordsetObject>(rsPtr);
                CallResult gridRes = Dispatch(rs, AdoTypes.Recordset, "GetRows", Arg(-1), Arg(MissingValue), Arg(MissingValue));
                Assert.True(gridRes.Failure is null, $"GetRows iter {i} failed: {gridRes.Failure}");
                using OwnedVariant grid = gridRes.Value!;
                NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(grid.Pointer->Pointer, 0, 0);
                Assert.Equal(i, (int)basePtr[0].Int64);
                Assert.Equal($"item-{i:D3}", ReadBstr(in basePtr[1]));
                Assert.Null(Dispatch(rs, AdoTypes.Recordset, "Close").Failure);
            }
            finally
            {
                Marshal.Release(rsPtr);
            }
        }

        Assert.Equal(1, cache.Misses);
        Assert.Equal(cmdIterations - 1, cache.Hits);
        double cmdHitRate = (double)cache.Hits / (cache.Hits + cache.Misses);
        Assert.True(cmdHitRate > 0.95, $"Expected > 95% ADO Command.Execute hit rate, got {cmdHitRate:P1}");

        // 2. Repeated Recordset.Open loop (30 iterations -> 1 new miss, 29 new hits)
        long hitsBeforeRs = cache.Hits;
        long missesBeforeRs = cache.Misses;
        const int rsIterations = 30;
        for (int i = 0; i < rsIterations; i++)
        {
            AdoRecordsetObject rs = CreateAdoRecordset(out _);
            CallResult openRes = Dispatch(rs, AdoTypes.Recordset, "Open", Arg("SELECT ID, Val FROM Items ORDER BY ID"), ArgDispatch(connPtr), Arg(0), Arg(1), Arg(1));
            Assert.True(openRes.Failure is null, $"Recordset.Open iter {i} failed: {openRes.Failure}");
            openRes.ReleaseUntaken();
            Assert.Null(Dispatch(rs, AdoTypes.Recordset, "Close").Failure);
        }
        Assert.Equal(missesBeforeRs + 1, cache.Misses);
        Assert.Equal(hitsBeforeRs + rsIterations - 1, cache.Hits);

        // 3. Explicit transaction bypass: Transactions.Depth > 0 never reads or pollutes committed PlanCache
        CallResult beginTx = Dispatch(conn, AdoTypes.Connection, "BeginTrans");
        Assert.Null(beginTx.Failure);
        beginTx.ReleaseUntaken();
        Assert.Null(session.ActivePlanCache);
        long hitsBeforeTx = cache.Hits;
        long missesBeforeTx = cache.Misses;
        {
            AdoRecordsetObject txRs = CreateAdoRecordset(out _);
            CallResult openTx = Dispatch(txRs, AdoTypes.Recordset, "Open", Arg("SELECT ID, Name FROM Items WHERE ID = 5"), ArgDispatch(connPtr), Arg(0), Arg(1), Arg(1));
            Assert.True(openTx.Failure is null, $"Tx Recordset.Open failed: {openTx.Failure}");
            openTx.ReleaseUntaken();
            Assert.Null(Dispatch(txRs, AdoTypes.Recordset, "Close").Failure);
        }
        Assert.Equal(hitsBeforeTx, cache.Hits);
        Assert.Equal(missesBeforeTx, cache.Misses);
        Assert.Null(Dispatch(conn, AdoTypes.Connection, "RollbackTrans").Failure);
        Assert.Same(cache, session.ActivePlanCache);

        // 4. DDL invalidation: CREATE INDEX, ALTER TABLE, DROP TABLE each bump SchemaGeneration and clear cache
        string[] ddlStatements =
        [
            "CREATE INDEX IX_Items_Val ON Items (Val)",
            "ALTER TABLE Items ADD COLUMN Extra LONG",
            "DROP TABLE TempDrop",
        ];
        foreach (string ddl in ddlStatements)
        {
            // Ensure cache has at least one entry before DDL
            AdoRecordsetObject warmRs = CreateAdoRecordset(out _);
            Assert.Null(Dispatch(warmRs, AdoTypes.Recordset, "Open", Arg("SELECT ID, Val FROM Items"), ArgDispatch(connPtr), Arg(0), Arg(1), Arg(1)).Failure);
            Assert.Null(Dispatch(warmRs, AdoTypes.Recordset, "Close").Failure);
            Assert.True(cache.Count > 0);

            long genBefore = cache.CurrentSchemaGeneration;
            CallResult ddlRes = Dispatch(conn, AdoTypes.Connection, "Execute", Arg(ddl), Arg(MissingValue), Arg(128));
            Assert.True(ddlRes.Failure is null, $"ADO DDL '{ddl}' failed: {ddlRes.Failure}");
            ddlRes.ReleaseUntaken();

            Assert.True(cache.CurrentSchemaGeneration > genBefore, $"DDL '{ddl}' did not advance SchemaGeneration");
            Assert.Equal(0, cache.Count);
        }

        Assert.Null(Dispatch(conn, AdoTypes.Connection, "Close").Failure);
    }

    [Fact]
    public void OleDb_Command_uses_64MiB_on_demand_spill_hits_PreparedPlanCache_and_invalidates_on_DDL()
    {
        string dbPath = CreateSeedDatabase("oledb-perf6-perf7.accdb", db =>
        {
            ExecDao(db, "CREATE TABLE Items (ID LONG PRIMARY KEY, Val LONG, Name TEXT(40))");
            ExecDao(db, "CREATE TABLE TempDrop (K LONG PRIMARY KEY)");
            for (int i = 1; i <= 40; i++)
            {
                ExecDao(db, $"INSERT INTO Items (ID, Val, Name) VALUES ({i}, {i * 5}, 'ole-{i:D2}')");
            }
        });

        nint dsUnk = 0;
        nint dbProps = 0;
        nint dbInit = 0;
        nint createSess = 0;
        nint sessUnk = 0;
        nint createCmd = 0;
        nint txLocal = 0;
        nint cmdText = 0;
        nint cmdPrep = 0;
        nint cmdAcc = 0;
        nuint hParamAcc = 0;
        try
        {
            Assert.Equal(0, OleDbDataSourceObject.CreateOwn(_adoBinding, 0, ComIids.IUnknown, &dsUnk));
            Assert.Equal(0, OleDbQi(dsUnk, OleDbIids.IDBProperties, out dbProps));
            Assert.Equal(0, OleDbQi(dsUnk, OleDbIids.IDBInitialize, out dbInit));
            Assert.Equal(0, OleDbQi(dsUnk, OleDbIids.IDBCreateSession, out createSess));

            using OwnedVariant dsVal = OwnedVariant.FromText(dbPath);
            DbProp prop = new()
            {
                PropertyId = OleDbPropIds.InitDataSource,
                Options = OleDbConstants.DBPROPOPTIONS_REQUIRED,
                Status = 0,
                ColId = default,
                Value = *dsVal.Pointer,
            };
            DbPropSet propSet = new()
            {
                Properties = &prop,
                PropertyCount = 1,
                PropertySetGuid = OleDbPropSetGuids.DbInit,
            };
            Assert.Equal(0, ((delegate* unmanaged<nint, uint, DbPropSet*, int>)(*(nint**)dbProps)[5])(dbProps, 1, &propSet));
            Assert.Equal(0, ((delegate* unmanaged<nint, int>)(*(nint**)dbInit)[3])(dbInit));

            Guid iidUnknown = ComIids.IUnknown;
            Assert.Equal(0, ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)createSess)[3])(createSess, 0, &iidUnknown, &sessUnk));
            OleDbSessionObject sessionObj = ComObject.Recover<OleDbSessionObject>(sessUnk);
            Assert.Equal(0, OleDbQi(sessUnk, OleDbIids.IDBCreateCommand, out createCmd));
            Assert.Equal(0, OleDbQi(sessUnk, OleDbIids.ITransactionLocal, out txLocal));

            Guid iidCommandText = OleDbIids.ICommandText;
            Assert.Equal(0, ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)createCmd)[3])(createCmd, 0, &iidCommandText, &cmdText));
            OleDbCommandObject cmdObj = ComObject.Recover<OleDbCommandObject>(cmdText);
            Assert.Equal(0, OleDbQi(cmdText, OleDbIids.ICommandPrepare, out cmdPrep));
            Assert.Equal(0, OleDbQi(cmdText, OleDbIids.IAccessor, out cmdAcc));

            string selectSql = "SELECT ID, Name FROM Items WHERE ID = ?";
            fixed (char* pSql = selectSql)
            {
                Guid dialect = OleDbDialectGuids.Default;
                Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, char*, int>)(*(nint**)cmdText)[7])(cmdText, &dialect, pSql));
            }
            Assert.Equal(0, ((delegate* unmanaged<nint, uint, int>)(*(nint**)cmdPrep)[3])(cmdPrep, 40));

            DbBinding paramBinding = new()
            {
                Ordinal = 1,
                ObValue = 0,
                ObLength = 0,
                ObStatus = 0,
                Part = OleDbConstants.DBPART_VALUE,
                MemOwner = OleDbConstants.DBMEMOWNER_CLIENTOWNED,
                ParamIO = OleDbConstants.DBPARAMIO_INPUT,
                MaxLen = 4,
                Type = OleDbConstants.DBTYPE_I4,
            };
            Assert.Equal(0, ((delegate* unmanaged<nint, uint, ulong, DbBinding*, ulong, nuint*, uint*, int>)(*(nint**)cmdAcc)[4])(
                cmdAcc, OleDbConstants.DBACCESSOR_PARAMETERDATA, 1, &paramBinding, 4, &hParamAcc, null));

            PreparedPlanCache cache = sessionObj.PlanCache;
            const int iterations = 40;
            for (int i = 1; i <= iterations; i++)
            {
                int idParam = i;
                DbParams pParams = new() { Data = (byte*)&idParam, ParamSets = 1, Accessor = hParamAcc };
                long rowsAffected = -1;
                nint rowset = 0;
                Guid iidRowset = OleDbIids.IRowset;
                int hr = ((delegate* unmanaged<nint, nint, Guid*, DbParams*, long*, nint*, int>)(*(nint**)cmdText)[4])(
                    cmdText, 0, &iidRowset, &pParams, &rowsAffected, &rowset);
                Assert.Equal(0, hr);
                Assert.NotEqual(0, rowset);
                OleDbRelease(rowset);
            }

            // Perf-6 check: on-demand 64 MiB spill options with 0 temp files materialized on resident query
            Assert.NotNull(cmdObj.LastSelectExecutionOptions);
            Assert.True(cmdObj.LastSelectExecutionOptions!.OnDemandSpillOnly);
            Assert.Equal(SqlExecutionOptions.DefaultOnDemandBudgetBytes, cmdObj.LastSelectExecutionOptions.Budget!.OrdinaryLimitBytes);
            LazySqlTempStore lazyStore = Assert.IsType<LazySqlTempStore>(cmdObj.LastSelectExecutionOptions.TempStore);
            Assert.False(lazyStore.IsMaterialized);

            // Perf-7 check: 1 miss, 39 hits = 97.5% > 95%
            Assert.Equal(1, cache.Misses);
            Assert.Equal(iterations - 1, cache.Hits);
            Assert.True((double)cache.Hits / (cache.Hits + cache.Misses) > 0.95);

            // Transaction bypass check: StartTransaction disables ActivePlanCache
            uint txLevel = 0;
            Assert.Equal(0, ((delegate* unmanaged<nint, int, uint, nint, uint*, int>)(*(nint**)txLocal)[7])(
                txLocal, OleDbConstants.ISOLATIONLEVEL_READCOMMITTED, 0, 0, &txLevel));
            Assert.Equal(1u, txLevel);
            Assert.Null(sessionObj.ActivePlanCache);
            long hitsInTxBefore = cache.Hits;
            long missesInTxBefore = cache.Misses;
            {
                int idParam = 7;
                DbParams pParams = new() { Data = (byte*)&idParam, ParamSets = 1, Accessor = hParamAcc };
                long ra = -1;
                nint rs = 0;
                Guid iidRowset = OleDbIids.IRowset;
                Assert.Equal(0, ((delegate* unmanaged<nint, nint, Guid*, DbParams*, long*, nint*, int>)(*(nint**)cmdText)[4])(
                    cmdText, 0, &iidRowset, &pParams, &ra, &rs));
                OleDbRelease(rs);
            }
            Assert.Equal(hitsInTxBefore, cache.Hits);
            Assert.Equal(missesInTxBefore, cache.Misses);
            Assert.Equal(0, ((delegate* unmanaged<nint, nint, int, int, int>)(*(nint**)txLocal)[4])(txLocal, 0, 0, 0)); // Abort
            Assert.Same(cache, sessionObj.ActivePlanCache);

            // DDL invalidation check: CREATE INDEX, ALTER TABLE, DROP TABLE
            string[] ddlStatements =
            [
                "CREATE INDEX IX_OleItems_Val ON Items (Val)",
                "ALTER TABLE Items ADD COLUMN Extra LONG",
                "DROP TABLE TempDrop",
            ];
            foreach (string ddl in ddlStatements)
            {
                // Populate cache before DDL
                nint warmCmd = 0;
                Assert.Equal(0, ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)createCmd)[3])(createCmd, 0, &iidCommandText, &warmCmd));
                try
                {
                    fixed (char* pWarm = "SELECT ID, Val FROM Items")
                    {
                        Guid dialect = OleDbDialectGuids.Default;
                        Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, char*, int>)(*(nint**)warmCmd)[7])(warmCmd, &dialect, pWarm));
                    }
                    long ra = -1;
                    nint rs = 0;
                    Guid iidRowset = OleDbIids.IRowset;
                    Assert.Equal(0, ((delegate* unmanaged<nint, nint, Guid*, DbParams*, long*, nint*, int>)(*(nint**)warmCmd)[4])(warmCmd, 0, &iidRowset, null, &ra, &rs));
                    OleDbRelease(rs);
                    Assert.True(cache.Count > 0);

                    long genBefore = cache.CurrentSchemaGeneration;
                    fixed (char* pDdl = ddl)
                    {
                        Guid dialect = OleDbDialectGuids.Default;
                        Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, char*, int>)(*(nint**)warmCmd)[7])(warmCmd, &dialect, pDdl));
                    }
                    Guid iidNull = Guid.Empty;
                    Assert.Equal(0, ((delegate* unmanaged<nint, nint, Guid*, DbParams*, long*, nint*, int>)(*(nint**)warmCmd)[4])(warmCmd, 0, &iidNull, null, &ra, null));
                    Assert.True(cache.CurrentSchemaGeneration > genBefore, $"OLE DB DDL '{ddl}' did not advance SchemaGeneration");
                    Assert.Equal(0, cache.Count);
                }
                finally
                {
                    OleDbRelease(warmCmd);
                }
            }
        }
        finally
        {
            if (cmdAcc != 0 && hParamAcc != 0)
            {
                uint rc = 0;
                _ = ((delegate* unmanaged<nint, nuint, uint*, int>)(*(nint**)cmdAcc)[6])(cmdAcc, hParamAcc, &rc);
            }
            OleDbRelease(cmdAcc);
            OleDbRelease(cmdPrep);
            OleDbRelease(cmdText);
            OleDbRelease(txLocal);
            OleDbRelease(createCmd);
            OleDbRelease(sessUnk);
            OleDbRelease(createSess);
            OleDbRelease(dbInit);
            OleDbRelease(dbProps);
            OleDbRelease(dsUnk);
        }
    }

    [Fact]
    public void Odbc_SQLPrepare_SQLExecute_loop_hits_PreparedPlanCache_uses_on_demand_spill_and_invalidates_on_DDL()
    {
        string dbPath = CreateSeedDatabase("odbc-perf6-perf7.accdb", db =>
        {
            ExecDao(db, "CREATE TABLE Items (ID LONG PRIMARY KEY, Val LONG, Name TEXT(40))");
            ExecDao(db, "CREATE TABLE TempDrop (K LONG PRIMARY KEY)");
            for (int i = 1; i <= 60; i++)
            {
                ExecDao(db, $"INSERT INTO Items (ID, Val, Name) VALUES ({i}, {i * 3}, 'odbc-{i:D3}')");
            }
        });

        nint hEnv = 0, hDbc = 0, hStmt = 0;
        try
        {
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLAllocHandle(SQL_HANDLE_ENV, SQL_NULL_HANDLE, &hEnv));
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLSetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, (void*)SQL_OV_ODBC3_80, 0));
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLAllocHandle(SQL_HANDLE_DBC, hEnv, &hDbc));

            string connStr = $"Driver={{CalcDb ODBC Driver}};DBQ={{{dbPath}}};ReadOnly=0;";
            fixed (char* pIn = connStr)
            {
                ushort* pOut = stackalloc ushort[512];
                short outLen = 0;
                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLDriverConnectW(hDbc, 0, (ushort*)pIn, (short)connStr.Length, pOut, 512, &outLen, SQL_DRIVER_NOPROMPT));
            }
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLAllocHandle(SQL_HANDLE_STMT, hDbc, &hStmt));

            Assert.True(OdbcDriver.Handles.TryGet<OdbcConnectionHandle>(SQL_HANDLE_DBC, hDbc, out OdbcConnectionHandle? dbc));
            Assert.True(OdbcDriver.Handles.TryGet<OdbcStatementHandle>(SQL_HANDLE_STMT, hStmt, out OdbcStatementHandle? stmt));
            OdbcOpenDatabase openDb = dbc!.Database!;
            PreparedPlanCache cache = openDb.PlanCache;

            string sql = "SELECT ID, Name FROM Items WHERE ID = ?";
            fixed (char* pSql = sql)
            {
                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLPrepareW(hStmt, (ushort*)pSql, sql.Length));
            }

            int paramId = 1;
            nint paramInd = sizeof(int);
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLBindParameter(
                hStmt,
                1,
                SQL_PARAM_INPUT,
                SQL_C_SLONG,
                SQL_INTEGER,
                10,
                0,
                &paramId,
                sizeof(int),
                &paramInd));

            const int iterations = 50;
            ushort* nameBuf = stackalloc ushort[64];
            for (int i = 1; i <= iterations; i++)
            {
                paramId = i;
                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLExecute(hStmt));

                // Perf-6 check: on-demand lazy temp store attached with 0 files materialized on resident query
                Assert.NotNull(stmt!.ActiveCursor);
                Assert.NotNull(stmt.ActiveCursor!.LazyTempStore);
                Assert.False(stmt.ActiveCursor.LazyTempStore!.IsMaterialized);

                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLFetch(hStmt));
                int outId = 0;
                nint idInd = 0;
                nint nameInd = 0;
                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLGetData(hStmt, 1, SQL_C_SLONG, &outId, sizeof(int), &idInd));
                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLGetData(hStmt, 2, SQL_C_WCHAR, nameBuf, 64 * sizeof(ushort), &nameInd));
                Assert.Equal(i, outId);
                Assert.Equal($"odbc-{i:D3}", new string((char*)nameBuf, 0, (int)(nameInd / 2)));
                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLCloseCursor(hStmt));
            }

            // Perf-7 check: 1 miss, 49 hits = 98% > 95%
            Assert.Equal(1, cache.Misses);
            Assert.Equal(iterations - 1, cache.Hits);
            double hitRate = (double)cache.Hits / (cache.Hits + cache.Misses);
            Assert.True(hitRate > 0.95, $"Expected > 95% ODBC SQLExecute hit rate, got {hitRate:P1}");

            // Manual transaction bypass: Transactions.Depth > 0 bypasses committed PlanCache
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLSetConnectAttrW(hDbc, SQL_ATTR_AUTOCOMMIT, (void*)SQL_AUTOCOMMIT_OFF, 0));
            string txInsertSql = "INSERT INTO TempDrop (K) VALUES (999)";
            fixed (char* pIns = txInsertSql)
            {
                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLExecDirectW(hStmt, (ushort*)pIns, txInsertSql.Length));
            }
            Assert.True(openDb.Transactions.Depth > 0);
            Assert.Null(openDb.ActivePlanCache);
            long hitsInTx = cache.Hits;
            long missesInTx = cache.Misses;
            string txSelectSql = "SELECT ID, Val FROM Items WHERE ID = 10";
            fixed (char* pTxSel = txSelectSql)
            {
                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLExecDirectW(hStmt, (ushort*)pTxSel, txSelectSql.Length));
            }
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLCloseCursor(hStmt));
            Assert.Equal(hitsInTx, cache.Hits);
            Assert.Equal(missesInTx, cache.Misses);
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLEndTran(SQL_HANDLE_DBC, hDbc, SQL_ROLLBACK));
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLSetConnectAttrW(hDbc, SQL_ATTR_AUTOCOMMIT, (void*)SQL_AUTOCOMMIT_ON, 0));
            Assert.Same(cache, openDb.ActivePlanCache);

            // DDL invalidation check: CREATE INDEX, ALTER TABLE, DROP TABLE
            string[] ddlStatements =
            [
                "CREATE INDEX IX_OdbcItems_Val ON Items (Val)",
                "ALTER TABLE Items ADD COLUMN Extra LONG",
                "DROP TABLE TempDrop",
            ];
            foreach (string ddl in ddlStatements)
            {
                string warmSql = "SELECT ID, Val FROM Items";
                fixed (char* pWarm = warmSql)
                {
                    Assert.Equal(SQL_SUCCESS, OdbcApi.SQLExecDirectW(hStmt, (ushort*)pWarm, warmSql.Length));
                }
                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLCloseCursor(hStmt));
                Assert.True(cache.Count > 0);

                long genBefore = cache.CurrentSchemaGeneration;
                fixed (char* pDdl = ddl)
                {
                    Assert.Equal(SQL_SUCCESS, OdbcApi.SQLExecDirectW(hStmt, (ushort*)pDdl, ddl.Length));
                }
                Assert.True(cache.CurrentSchemaGeneration > genBefore, $"ODBC DDL '{ddl}' did not advance SchemaGeneration");
                Assert.Equal(0, cache.Count);
            }
        }
        finally
        {
            if (hStmt != 0) _ = OdbcApi.SQLFreeHandle(SQL_HANDLE_STMT, hStmt);
            if (hDbc != 0)
            {
                _ = OdbcApi.SQLDisconnect(hDbc);
                _ = OdbcApi.SQLFreeHandle(SQL_HANDLE_DBC, hDbc);
            }
            if (hEnv != 0) _ = OdbcApi.SQLFreeHandle(SQL_HANDLE_ENV, hEnv);
        }
    }

    // --- Perf-4 ReadBatch / ADO GetRows multi-type parity & zero-leak tests ---

    [Fact]
    public void Ado_GetRows_ReadBatch_multi_type_parity_and_zero_leaks()
    {
        Guid g1 = new("11223344-5566-7788-99AA-BBCCDDEEFF01");
        Guid g2 = new("AABBCCDD-EEFF-0011-2233-445566778899");
        byte[] bin1 = [0x01, 0x02, 0x03, 0x04];
        byte[] bin3 = [0xDE, 0xAD, 0xBE, 0xEF];

        string dbPath = CreateSeedDatabase("ado-readbatch-parity.accdb", db =>
        {
            ExecDao(db,
                "CREATE TABLE AllScalar (" +
                "ID LONG PRIMARY KEY, " +
                "B BYTE, " +
                "S SHORT, " +
                "L LONG, " +
                "F SINGLE, " +
                "D DOUBLE, " +
                "C CURRENCY, " +
                "DT DATETIME, " +
                "YN YESNO, " +
                "T TEXT(40), " +
                "BIN VARBINARY(16))");

            ExecDao(db, "INSERT INTO AllScalar (ID, B, S, L, F, D, C, DT, YN, T, BIN) VALUES (1, 200, -12, 100000, 1.5, 3.25, 123.45, #2026-05-15 12:30:00#, True, 'hello', NULL)");
            ExecDao(db, "INSERT INTO AllScalar (ID, B, S, L, F, D, C, DT, YN, T, BIN) VALUES (2, NULL, NULL, NULL, NULL, NULL, NULL, NULL, False, NULL, NULL)");
            ExecDao(db, "INSERT INTO AllScalar (ID, B, S, L, F, D, C, DT, YN, T, BIN) VALUES (3, 7, 42, -999, -0.25, -42.5, -9.99, #2025-01-02#, True, '', NULL)");

            ExecDao(db, "CREATE TABLE DivFail (ID LONG PRIMARY KEY, Denom LONG, Label TEXT(20))");
            ExecDao(db, "INSERT INTO DivFail (ID, Denom, Label) VALUES (1, 2, 'ok-1')");
            ExecDao(db, "INSERT INTO DivFail (ID, Denom, Label) VALUES (2, 4, 'ok-2')");
            ExecDao(db, "INSERT INTO DivFail (ID, Denom, Label) VALUES (3, 0, 'boom-3')");
            ExecDao(db, "INSERT INTO DivFail (ID, Denom, Label) VALUES (4, 5, 'ok-4')");
        });

        // Create DECIMAL(10, 2) + GUID table and BIGINT table via ADO DDL
        // and insert exact embedded-NUL text ("ab\0cd") and binary byte arrays using ADO parameterized Command.
        AdoConnectionObject conn = OpenAdoConnection(dbPath, out nint connPtr);
        {
            Assert.Null(Dispatch(conn, AdoTypes.Connection, "Execute", Arg("CREATE TABLE DecGuid (ID LONG PRIMARY KEY, DECVAL DECIMAL(10, 2), G GUID)"), Arg(MissingValue), Arg(128)).Failure);
            Assert.Null(Dispatch(conn, AdoTypes.Connection, "Execute", Arg($"INSERT INTO DecGuid (ID, DECVAL, G) VALUES (1, 12345.67, '{{{g1:D}}}')"), Arg(MissingValue), Arg(128)).Failure);
            Assert.Null(Dispatch(conn, AdoTypes.Connection, "Execute", Arg($"INSERT INTO DecGuid (ID, DECVAL, G) VALUES (2, NULL, '{{{g2:D}}}')"), Arg(MissingValue), Arg(128)).Failure);

            Assert.Null(Dispatch(conn, AdoTypes.Connection, "Execute", Arg("CREATE TABLE BigInts (ID LONG PRIMARY KEY, BI BIGINT)"), Arg(MissingValue), Arg(128)).Failure);
            Assert.Null(Dispatch(conn, AdoTypes.Connection, "Execute", Arg("INSERT INTO BigInts (ID, BI) VALUES (1, 9000000000000)"), Arg(MissingValue), Arg(128)).Failure);
            Assert.Null(Dispatch(conn, AdoTypes.Connection, "Execute", Arg("INSERT INTO BigInts (ID, BI) VALUES (2, -9223372036854775808)"), Arg(MissingValue), Arg(128)).Failure);
            Assert.Null(Dispatch(conn, AdoTypes.Connection, "Execute", Arg("INSERT INTO BigInts (ID, BI) VALUES (3, NULL)"), Arg(MissingValue), Arg(128)).Failure);
        }
        {
            AdoCommandObject updCmd = CreateAdoCommand(connPtr, out _);
            Assert.Null(PutProp(updCmd, AdoTypes.Command, "CommandType", Arg(1)).Failure);
            Assert.Null(PutProp(updCmd, AdoTypes.Command, "CommandText", Arg("UPDATE AllScalar SET T = ?, BIN = ? WHERE ID = ?")).Failure);

            CallResult p1Res = Dispatch(updCmd, AdoTypes.Command, "CreateParameter", Arg("pT"), Arg(202), Arg(1), Arg(40), Arg("ab\0cd"));
            CallResult p2Res = Dispatch(updCmd, AdoTypes.Command, "CreateParameter", Arg("pB"), Arg(204), Arg(1), Arg(16), Arg(bin1));
            CallResult p3Res = Dispatch(updCmd, AdoTypes.Command, "CreateParameter", Arg("pId"), Arg(3), Arg(1), Arg(4), Arg(1));
            nint p1 = TakeObjectPtr(p1Res); _held.Add(p1);
            nint p2 = TakeObjectPtr(p2Res); _held.Add(p2);
            nint p3 = TakeObjectPtr(p3Res); _held.Add(p3);

            CallResult collRes = GetProp(updCmd, AdoTypes.Command, "Parameters");
            nint collPtr = TakeObjectPtr(collRes); _held.Add(collPtr);
            DispatchObject coll = ComObject.Recover<DispatchObject>(collPtr);
            Assert.Null(Dispatch(coll, AdoTypes.Parameters, "Append", ArgDispatch(p1)).Failure);
            Assert.Null(Dispatch(coll, AdoTypes.Parameters, "Append", ArgDispatch(p2)).Failure);
            Assert.Null(Dispatch(coll, AdoTypes.Parameters, "Append", ArgDispatch(p3)).Failure);
            Assert.Null(Dispatch(updCmd, AdoTypes.Command, "Execute", Arg(MissingValue), Arg(MissingValue), Arg(128)).Failure);

            // Also set binary payload on row 3
            AdoParameterObject p1Obj = ComObject.Recover<AdoParameterObject>(p1);
            AdoParameterObject p2Obj = ComObject.Recover<AdoParameterObject>(p2);
            AdoParameterObject p3Obj = ComObject.Recover<AdoParameterObject>(p3);
            Assert.Null(PutProp(p1Obj, AdoTypes.Parameter, "Value", Arg("")).Failure);
            Assert.Null(PutProp(p2Obj, AdoTypes.Parameter, "Value", Arg(bin3)).Failure);
            Assert.Null(PutProp(p3Obj, AdoTypes.Parameter, "Value", Arg(3)).Failure);
            Assert.Null(Dispatch(updCmd, AdoTypes.Command, "Execute", Arg(MissingValue), Arg(MissingValue), Arg(128)).Failure);
        }

        // 1. Server ForwardOnly (2, 0, 1) — unknown-count ReadBatch path (full GetRows(-1))
        {
            AdoRecordsetObject rs = CreateAdoRecordset(out _);
            Assert.Null(Dispatch(rs, AdoTypes.Recordset, "Open",
                Arg("SELECT ID, B, S, L, F, D, C, DT, YN, T, BIN FROM AllScalar ORDER BY ID"),
                ArgDispatch(connPtr), Arg(0), Arg(1), Arg(1)).Failure);

            int[] allOrdinals = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
            Assert.True(rs.TryGetReadBatchSelectSource(allOrdinals, out _));

            CallResult rowsRes = Dispatch(rs, AdoTypes.Recordset, "GetRows", Arg(-1), Arg(MissingValue), Arg(MissingValue));
            Assert.True(rowsRes.Failure is null, $"ForwardOnly GetRows failed: {rowsRes.Failure}");
            using (OwnedVariant grid = rowsRes.Value!)
            {
                VerifyAllScalarGrid(grid.Pointer->Pointer, bin1, bin3);
            }
            Assert.Equal((short)-1, (short)GetProp(rs, AdoTypes.Recordset, "EOF").Scalar.Int64);
            Assert.Null(Dispatch(rs, AdoTypes.Recordset, "Close").Failure);
        }

        // 2. Server ForwardOnly chunked GetRows(2) then GetRows(-1) (cursor positioning across calls)
        {
            AdoRecordsetObject rs = CreateAdoRecordset(out _);
            Assert.Null(Dispatch(rs, AdoTypes.Recordset, "Open",
                Arg("SELECT ID, B, S, L, F, D, C, DT, YN, T, BIN FROM AllScalar ORDER BY ID"),
                ArgDispatch(connPtr), Arg(0), Arg(1), Arg(1)).Failure);

            CallResult part1 = Dispatch(rs, AdoTypes.Recordset, "GetRows", Arg(2), Arg(MissingValue), Arg(MissingValue));
            Assert.True(part1.Failure is null, $"Chunk 1 failed: {part1.Failure}");
            using (OwnedVariant g1Var = part1.Value!)
            {
                (int Lower, int Count)[] shape = SafeArrays.Shape(g1Var.Pointer->Pointer);
                Assert.Equal(11, shape[0].Count);
                Assert.Equal(2, shape[1].Count);
                NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(g1Var.Pointer->Pointer, 0, 0);
                Assert.Equal(1, (int)basePtr[0].Int64);
                Assert.Equal("ab\0cd", ReadBstr(in basePtr[9]));
                Assert.Equal(2, (int)basePtr[11].Int64);
                Assert.Equal((ushort)VarType.Null, basePtr[11 + 9].Vt);
            }
            Assert.Equal((short)0, (short)GetProp(rs, AdoTypes.Recordset, "EOF").Scalar.Int64);

            CallResult part2 = Dispatch(rs, AdoTypes.Recordset, "GetRows", Arg(-1), Arg(MissingValue), Arg(MissingValue));
            Assert.True(part2.Failure is null, $"Chunk 2 failed: {part2.Failure}");
            using (OwnedVariant g2Var = part2.Value!)
            {
                (int Lower, int Count)[] shape = SafeArrays.Shape(g2Var.Pointer->Pointer);
                Assert.Equal(11, shape[0].Count);
                Assert.Equal(1, shape[1].Count);
                NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(g2Var.Pointer->Pointer, 0, 0);
                Assert.Equal(3, (int)basePtr[0].Int64);
                Assert.Equal(bin3, ReadByteArray(in basePtr[10]));
            }
            Assert.Equal((short)-1, (short)GetProp(rs, AdoTypes.Recordset, "EOF").Scalar.Int64);
            Assert.Null(Dispatch(rs, AdoTypes.Recordset, "Close").Failure);
        }

        // 3. Server Static (2, 3, 1) after MoveLast + MoveFirst — known-count direct-to-SAFEARRAY ReadBatch path!
        {
            AdoRecordsetObject rs = CreateAdoRecordset(out _);
            Assert.Null(Dispatch(rs, AdoTypes.Recordset, "Open",
                Arg("SELECT ID, B, S, L, F, D, C, DT, YN, T, BIN FROM AllScalar ORDER BY ID"),
                ArgDispatch(connPtr), Arg(3), Arg(1), Arg(1)).Failure);
            Assert.Null(Dispatch(rs, AdoTypes.Recordset, "MoveLast").Failure);
            Assert.Null(Dispatch(rs, AdoTypes.Recordset, "MoveFirst").Failure);
            Assert.True(rs.TryGetKnownViewCount(out int knownCount));
            Assert.Equal(3, knownCount);

            CallResult rowsRes = Dispatch(rs, AdoTypes.Recordset, "GetRows", Arg(-1), Arg(MissingValue), Arg(MissingValue));
            Assert.True(rowsRes.Failure is null, $"Static direct GetRows failed: {rowsRes.Failure}");
            using (OwnedVariant grid = rowsRes.Value!)
            {
                VerifyAllScalarGrid(grid.Pointer->Pointer, bin1, bin3);
            }
            // Gate 4 m-3: Server Static bookmark round-trip remains valid after ReadBatch GetRows
            Assert.Null(Dispatch(rs, AdoTypes.Recordset, "MoveFirst").Failure);
            CallResult bm = GetProp(rs, AdoTypes.Recordset, "Bookmark");
            Assert.Null(bm.Failure);
            Assert.True(bm.HasScalar ? bm.Scalar.Int64 > 0 : bm.Value!.Pointer->Int64 > 0);
            bm.ReleaseUntaken();
            Assert.Null(Dispatch(rs, AdoTypes.Recordset, "Close").Failure);
        }

        // 3b. Gate 4 m-3: BIGINT (adBigInt 20) via ReadBatch normalizes to scale-0 VT_DECIMAL (including long.MinValue)
        {
            AdoRecordsetObject rs = CreateAdoRecordset(out _);
            Assert.Null(Dispatch(rs, AdoTypes.Recordset, "Open",
                Arg("SELECT ID, BI FROM BigInts ORDER BY ID"),
                ArgDispatch(connPtr), Arg(0), Arg(1), Arg(1)).Failure);
            Assert.True(rs.TryGetReadBatchSelectSource([0, 1], out _));

            CallResult rowsRes = Dispatch(rs, AdoTypes.Recordset, "GetRows", Arg(-1), Arg(MissingValue), Arg(MissingValue));
            Assert.True(rowsRes.Failure is null, $"BigInts ReadBatch GetRows failed: {rowsRes.Failure}");
            using (OwnedVariant grid = rowsRes.Value!)
            {
                NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(grid.Pointer->Pointer, 0, 0);
                Assert.Equal((ushort)VarType.Decimal, basePtr[1].Vt);
                Assert.Equal(9000000000000m, OwnedVariant.ReadDecimal(in basePtr[1]).ToDecimal());
                Assert.Equal((ushort)VarType.Decimal, basePtr[3].Vt);
                Assert.Equal((decimal)long.MinValue, OwnedVariant.ReadDecimal(in basePtr[3]).ToDecimal());
                Assert.Equal((ushort)VarType.Null, basePtr[5].Vt);
            }
            Assert.Null(Dispatch(rs, AdoTypes.Recordset, "Close").Failure);
        }

        // 4. Decimal + GUID table cleanly falls back from ReadBatch and preserves exact VT_DECIMAL & braced GUID parity
        {
            AdoRecordsetObject rs = CreateAdoRecordset(out _);
            Assert.Null(Dispatch(rs, AdoTypes.Recordset, "Open",
                Arg("SELECT ID, DECVAL, G FROM DecGuid ORDER BY ID"),
                ArgDispatch(connPtr), Arg(0), Arg(1), Arg(1)).Failure);

            Assert.False(rs.TryGetReadBatchSelectSource([0, 1, 2], out _));

            CallResult rowsRes = Dispatch(rs, AdoTypes.Recordset, "GetRows", Arg(-1), Arg(MissingValue), Arg(MissingValue));
            Assert.True(rowsRes.Failure is null, $"DecGuid GetRows failed: {rowsRes.Failure}");
            using (OwnedVariant grid = rowsRes.Value!)
            {
                NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(grid.Pointer->Pointer, 0, 0);
                Assert.Equal(1, (int)basePtr[0].Int64);
                Assert.Equal((ushort)VarType.Decimal, basePtr[1].Vt);
                Assert.Equal(12345.67m, OwnedVariant.ReadDecimal(in basePtr[1]).ToDecimal());
                Assert.Equal(g1.ToString("B").ToUpperInvariant(), ReadBstr(in basePtr[2]));

                Assert.Equal(2, (int)basePtr[3].Int64);
                Assert.Equal((ushort)VarType.Null, basePtr[4].Vt);
                Assert.Equal(g2.ToString("B").ToUpperInvariant(), ReadBstr(in basePtr[5]));
            }
            Assert.Null(Dispatch(rs, AdoTypes.Recordset, "Close").Failure);
        }

        // 5. Error-path zero-leak check: WHERE 100 \ Denom > 0 fails on row 3 (Denom=0), but GetRows(2) succeeds cleanly
        //    and GetRows(-1) fails cleanly without leaking rows 1..2 BSTRs.
        {
            AdoRecordsetObject rsLimit = CreateAdoRecordset(out _);
            Assert.Null(Dispatch(rsLimit, AdoTypes.Recordset, "Open",
                Arg("SELECT ID, Label FROM DivFail WHERE (100 \\ Denom) > 0"),
                ArgDispatch(connPtr), Arg(0), Arg(1), Arg(1)).Failure);
            CallResult okTwo = Dispatch(rsLimit, AdoTypes.Recordset, "GetRows", Arg(2), Arg(MissingValue), Arg(MissingValue));
            Assert.True(okTwo.Failure is null, $"GetRows(2) before row-3 div-by-zero should succeed: {okTwo.Failure}");
            using (OwnedVariant g = okTwo.Value!)
            {
                NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(g.Pointer->Pointer, 0, 0);
                Assert.Equal(1, (int)basePtr[0].Int64);
                Assert.Equal("ok-1", ReadBstr(in basePtr[1]));
                Assert.Equal(2, (int)basePtr[2].Int64);
                Assert.Equal("ok-2", ReadBstr(in basePtr[3]));
            }
            // Gate 4 M-2: row 3 failed WHERE after row 2; cursor MUST land at EOF (NOT skip to row 4 with EOF=False!).
            Assert.Equal((short)-1, (short)GetProp(rsLimit, AdoTypes.Recordset, "EOF").Scalar.Int64);
            Assert.Null(Dispatch(rsLimit, AdoTypes.Recordset, "Close").Failure);

            AdoRecordsetObject rsAll = CreateAdoRecordset(out _);
            Assert.Null(Dispatch(rsAll, AdoTypes.Recordset, "Open",
                Arg("SELECT ID, Label FROM DivFail WHERE (100 \\ Denom) > 0"),
                ArgDispatch(connPtr), Arg(0), Arg(1), Arg(1)).Failure);
            CallResult failAll = Dispatch(rsAll, AdoTypes.Recordset, "GetRows", Arg(-1), Arg(MissingValue), Arg(MissingValue));
            Assert.NotNull(failAll.Failure);
            Assert.Null(Dispatch(rsAll, AdoTypes.Recordset, "Close").Failure);
        }

        Assert.Null(Dispatch(conn, AdoTypes.Connection, "Close").Failure);
    }

    private static void VerifyAllScalarGrid(nint psa, byte[] bin1, byte[] bin3)
    {
        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
        Assert.Equal(2, shape.Length);
        Assert.Equal(11, shape[0].Count);
        Assert.Equal(3, shape[1].Count);

        NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0);

        // Row 0
        Assert.Equal((ushort)VarType.I4, basePtr[0].Vt);
        Assert.Equal(1, (int)basePtr[0].Int64);
        Assert.Equal((ushort)VarType.I2, basePtr[1].Vt); // Server cursor widens Byte -> VT_I2
        Assert.Equal((short)200, (short)basePtr[1].Int64);
        Assert.Equal((ushort)VarType.I2, basePtr[2].Vt);
        Assert.Equal((short)-12, (short)basePtr[2].Int64);
        Assert.Equal((ushort)VarType.I4, basePtr[3].Vt);
        Assert.Equal(100000, (int)basePtr[3].Int64);
        Assert.Equal((ushort)VarType.R4, basePtr[4].Vt);
        Assert.Equal(1.5f, BitConverter.Int32BitsToSingle((int)basePtr[4].Int64));
        Assert.Equal((ushort)VarType.R8, basePtr[5].Vt);
        Assert.Equal(3.25, basePtr[5].Double);
        Assert.Equal((ushort)VarType.Currency, basePtr[6].Vt);
        Assert.Equal(1234500L, basePtr[6].Int64);
        Assert.Equal((ushort)VarType.Date, basePtr[7].Vt);
        Assert.Equal(new DateTime(2026, 5, 15, 12, 30, 0).ToOADate(), basePtr[7].Double, 1e-6);
        Assert.Equal((ushort)VarType.Bool, basePtr[8].Vt);
        Assert.Equal((short)-1, (short)basePtr[8].Int64);
        Assert.Equal("ab\0cd", ReadBstr(in basePtr[9]));
        Assert.Equal(bin1, ReadByteArray(in basePtr[10]));

        // Row 1 (Nulls + False)
        NativeVariant* r1 = basePtr + 11;
        Assert.Equal(2, (int)r1[0].Int64);
        for (int c = 1; c <= 7; c++)
        {
            Assert.Equal((ushort)VarType.Null, r1[c].Vt);
        }
        Assert.Equal((ushort)VarType.Bool, r1[8].Vt);
        Assert.Equal((short)0, (short)r1[8].Int64);
        Assert.Equal((ushort)VarType.Null, r1[9].Vt);
        Assert.Equal((ushort)VarType.Null, r1[10].Vt);

        // Row 2 (empty string + negative numbers + binary)
        NativeVariant* r2 = basePtr + 22;
        Assert.Equal(3, (int)r2[0].Int64);
        Assert.Equal((ushort)VarType.I2, r2[1].Vt);
        Assert.Equal((short)7, (short)r2[1].Int64);
        Assert.Equal((short)42, (short)r2[2].Int64);
        Assert.Equal(-999, (int)r2[3].Int64);
        Assert.Equal(-0.25f, BitConverter.Int32BitsToSingle((int)r2[4].Int64));
        Assert.Equal(-42.5, r2[5].Double);
        Assert.Equal(-99900L, r2[6].Int64);
        Assert.Equal(new DateTime(2025, 1, 2).ToOADate(), r2[7].Double, 1e-6);
        Assert.Equal((short)-1, (short)r2[8].Int64);
        Assert.Equal(string.Empty, ReadBstr(in r2[9]));
        Assert.Equal(bin3, ReadByteArray(in r2[10]));
    }

    // --- Gate 4 B-1 & M-1 regression tests ---

    [Fact]
    public void Gate4_B1_transaction_prepared_select_cannot_poison_committed_PreparedPlanCache_in_OleDb_and_Odbc()
    {
        string dbPath = CreateSeedDatabase("gate4-b1-tx-prepare.accdb", db =>
        {
            ExecDao(db, "CREATE TABLE T (ID LONG PRIMARY KEY, V LONG)");
            ExecDao(db, "INSERT INTO T (ID, V) VALUES (1, 10)");
            ExecDao(db, "INSERT INTO T (ID, V) VALUES (2, 20)");
        });

        // 1. OLE DB: Prepare inside StartTransaction (BoundSchemaGeneration == 0) -> Abort -> Execute at Depth 0
        //    must NEVER admit a plan into the committed PlanCache.
        nint dsUnk = 0, dbProps = 0, dbInit = 0, createSess = 0, sessUnk = 0, createCmd = 0, txLocal = 0, cmdText = 0, cmdPrep = 0;
        try
        {
            Assert.Equal(0, OleDbDataSourceObject.CreateOwn(_adoBinding, 0, ComIids.IUnknown, &dsUnk));
            Assert.Equal(0, OleDbQi(dsUnk, OleDbIids.IDBProperties, out dbProps));
            Assert.Equal(0, OleDbQi(dsUnk, OleDbIids.IDBInitialize, out dbInit));
            Assert.Equal(0, OleDbQi(dsUnk, OleDbIids.IDBCreateSession, out createSess));

            using OwnedVariant dsVal = OwnedVariant.FromText(dbPath);
            DbProp prop = new()
            {
                PropertyId = OleDbPropIds.InitDataSource,
                Options = OleDbConstants.DBPROPOPTIONS_REQUIRED,
                Value = *dsVal.Pointer,
            };
            DbPropSet propSet = new() { Properties = &prop, PropertyCount = 1, PropertySetGuid = OleDbPropSetGuids.DbInit };
            Assert.Equal(0, ((delegate* unmanaged<nint, uint, DbPropSet*, int>)(*(nint**)dbProps)[5])(dbProps, 1, &propSet));
            Assert.Equal(0, ((delegate* unmanaged<nint, int>)(*(nint**)dbInit)[3])(dbInit));

            Guid iidUnknown = ComIids.IUnknown;
            Assert.Equal(0, ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)createSess)[3])(createSess, 0, &iidUnknown, &sessUnk));
            OleDbSessionObject sessionObj = ComObject.Recover<OleDbSessionObject>(sessUnk);
            Assert.Equal(0, OleDbQi(sessUnk, OleDbIids.IDBCreateCommand, out createCmd));
            Assert.Equal(0, OleDbQi(sessUnk, OleDbIids.ITransactionLocal, out txLocal));

            uint txLevel = 0;
            Assert.Equal(0, ((delegate* unmanaged<nint, int, uint, nint, uint*, int>)(*(nint**)txLocal)[7])(
                txLocal, OleDbConstants.ISOLATIONLEVEL_READCOMMITTED, 0, 0, &txLevel));

            Guid iidCmdText = OleDbIids.ICommandText;
            Assert.Equal(0, ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)createCmd)[3])(createCmd, 0, &iidCmdText, &cmdText));
            Assert.Equal(0, OleDbQi(cmdText, OleDbIids.ICommandPrepare, out cmdPrep));
            fixed (char* pSql = "SELECT ID, V FROM T WHERE V = 10")
            {
                Guid dialect = OleDbDialectGuids.Default;
                Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, char*, int>)(*(nint**)cmdText)[7])(cmdText, &dialect, pSql));
            }
            Assert.Equal(0, ((delegate* unmanaged<nint, uint, int>)(*(nint**)cmdPrep)[3])(cmdPrep, 1));

            // Abort transaction, then execute the transaction-prepared command at Depth == 0
            Assert.Equal(0, ((delegate* unmanaged<nint, nint, int, int, int>)(*(nint**)txLocal)[4])(txLocal, 0, 0, 0));
            long ra = -1;
            nint rs = 0;
            Guid iidRowset = OleDbIids.IRowset;
            Assert.Equal(0, ((delegate* unmanaged<nint, nint, Guid*, DbParams*, long*, nint*, int>)(*(nint**)cmdText)[4])(
                cmdText, 0, &iidRowset, null, &ra, &rs));
            OleDbRelease(rs);

            Assert.Equal(0, sessionObj.PlanCache.Count);
            Assert.Equal(0, sessionObj.PlanCache.Hits);
            Assert.Equal(0, sessionObj.PlanCache.Misses);
        }
        finally
        {
            OleDbRelease(cmdPrep);
            OleDbRelease(cmdText);
            OleDbRelease(txLocal);
            OleDbRelease(createCmd);
            OleDbRelease(sessUnk);
            OleDbRelease(createSess);
            OleDbRelease(dbInit);
            OleDbRelease(dbProps);
            OleDbRelease(dsUnk);
        }

        // 2. ODBC: uncommitted DDL inside manual tx -> SQLPrepareW -> SQL_ROLLBACK -> SQLExecute at Depth 0
        //    must NEVER admit the rolled-back overlay plan into committed PlanCache.
        nint hEnv = 0, hDbc = 0, hStmt = 0, hPrepStmt = 0;
        try
        {
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLAllocHandle(SQL_HANDLE_ENV, SQL_NULL_HANDLE, &hEnv));
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLSetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, (void*)SQL_OV_ODBC3_80, 0));
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLAllocHandle(SQL_HANDLE_DBC, hEnv, &hDbc));

            string connStr = $"Driver={{CalcDb ODBC Driver}};DBQ={{{dbPath}}};ReadOnly=0;";
            fixed (char* pIn = connStr)
            {
                ushort* pOut = stackalloc ushort[512];
                short outLen = 0;
                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLDriverConnectW(hDbc, 0, (ushort*)pIn, (short)connStr.Length, pOut, 512, &outLen, SQL_DRIVER_NOPROMPT));
            }
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLAllocHandle(SQL_HANDLE_STMT, hDbc, &hStmt));
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLAllocHandle(SQL_HANDLE_STMT, hDbc, &hPrepStmt));

            Assert.True(OdbcDriver.Handles.TryGet<OdbcConnectionHandle>(SQL_HANDLE_DBC, hDbc, out OdbcConnectionHandle? dbc));
            OdbcOpenDatabase openDb = dbc!.Database!;

            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLSetConnectAttrW(hDbc, SQL_ATTR_AUTOCOMMIT, (void*)SQL_AUTOCOMMIT_OFF, 0));
            string txStartDml = "INSERT INTO T (ID, V) VALUES (3, 30)";
            fixed (char* pDml = txStartDml)
            {
                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLExecDirectW(hStmt, (ushort*)pDml, txStartDml.Length));
            }
            Assert.True(openDb.Transactions.Depth > 0);
            Assert.Null(openDb.ActivePlanCache);

            string selSql = "SELECT ID, V FROM T WHERE V = 10";
            fixed (char* pSel = selSql)
            {
                Assert.Equal(SQL_SUCCESS, OdbcApi.SQLPrepareW(hPrepStmt, (ushort*)pSel, selSql.Length));
            }
            Assert.True(OdbcDriver.Handles.TryGet<OdbcStatementHandle>(SQL_HANDLE_STMT, hPrepStmt, out OdbcStatementHandle? prepStmtHandle));
            Assert.Equal(0L, prepStmtHandle!.PreparedStatement!.BoundSelect!.BoundSchemaGeneration);

            // Rollback transaction, switch back to autocommit (Depth == 0), then execute hPrepStmt
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLEndTran(SQL_HANDLE_DBC, hDbc, SQL_ROLLBACK));
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLSetConnectAttrW(hDbc, SQL_ATTR_AUTOCOMMIT, (void*)SQL_AUTOCOMMIT_ON, 0));
            Assert.Equal(0, openDb.Transactions.Depth);

            // Executing the tx-prepared (BoundSchemaGeneration == 0) statement at Depth == 0 MUST succeed
            // without admitting any entry into committed PlanCache (Gate 4 B-1).
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLExecute(hPrepStmt));
            Assert.Equal(SQL_SUCCESS, OdbcApi.SQLCloseCursor(hPrepStmt));
            Assert.Equal(0, openDb.PlanCache.Count);
            Assert.Equal(0, openDb.PlanCache.Hits);
            Assert.Equal(0, openDb.PlanCache.Misses);
        }
        finally
        {
            if (hPrepStmt != 0) _ = OdbcApi.SQLFreeHandle(SQL_HANDLE_STMT, hPrepStmt);
            if (hStmt != 0) _ = OdbcApi.SQLFreeHandle(SQL_HANDLE_STMT, hStmt);
            if (hDbc != 0)
            {
                _ = OdbcApi.SQLDisconnect(hDbc);
                _ = OdbcApi.SQLFreeHandle(SQL_HANDLE_DBC, hDbc);
            }
            if (hEnv != 0) _ = OdbcApi.SQLFreeHandle(SQL_HANDLE_ENV, hEnv);
        }
    }

    [Fact]
    public void Gate4_M1_OleDb_sibling_sessions_on_same_DataSource_invalidate_PlanCache_on_DDL()
    {
        string dbPath = CreateSeedDatabase("gate4-m1-oledb-siblings.accdb", db =>
        {
            ExecDao(db, "CREATE TABLE T (ID LONG PRIMARY KEY, V LONG)");
            ExecDao(db, "INSERT INTO T (ID, V) VALUES (1, 100)");
        });

        nint dsUnk = 0, dbProps = 0, dbInit = 0, createSess = 0;
        nint sess1Unk = 0, sess2Unk = 0, createCmd1 = 0, createCmd2 = 0, cmd1 = 0, cmd2 = 0;
        try
        {
            Assert.Equal(0, OleDbDataSourceObject.CreateOwn(_adoBinding, 0, ComIids.IUnknown, &dsUnk));
            Assert.Equal(0, OleDbQi(dsUnk, OleDbIids.IDBProperties, out dbProps));
            Assert.Equal(0, OleDbQi(dsUnk, OleDbIids.IDBInitialize, out dbInit));
            Assert.Equal(0, OleDbQi(dsUnk, OleDbIids.IDBCreateSession, out createSess));

            using OwnedVariant dsVal = OwnedVariant.FromText(dbPath);
            DbProp prop = new()
            {
                PropertyId = OleDbPropIds.InitDataSource,
                Options = OleDbConstants.DBPROPOPTIONS_REQUIRED,
                Value = *dsVal.Pointer,
            };
            DbPropSet propSet = new() { Properties = &prop, PropertyCount = 1, PropertySetGuid = OleDbPropSetGuids.DbInit };
            Assert.Equal(0, ((delegate* unmanaged<nint, uint, DbPropSet*, int>)(*(nint**)dbProps)[5])(dbProps, 1, &propSet));
            Assert.Equal(0, ((delegate* unmanaged<nint, int>)(*(nint**)dbInit)[3])(dbInit));

            Guid iidUnknown = ComIids.IUnknown;
            Guid iidCmdText = OleDbIids.ICommandText;
            Guid iidRowset = OleDbIids.IRowset;
            Guid iidNull = Guid.Empty;
            Guid dialect = OleDbDialectGuids.Default;

            Assert.Equal(0, ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)createSess)[3])(createSess, 0, &iidUnknown, &sess1Unk));
            Assert.Equal(0, ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)createSess)[3])(createSess, 0, &iidUnknown, &sess2Unk));
            OleDbSessionObject s1 = ComObject.Recover<OleDbSessionObject>(sess1Unk);
            OleDbSessionObject s2 = ComObject.Recover<OleDbSessionObject>(sess2Unk);

            Assert.Equal(0, OleDbQi(sess1Unk, OleDbIids.IDBCreateCommand, out createCmd1));
            Assert.Equal(0, OleDbQi(sess2Unk, OleDbIids.IDBCreateCommand, out createCmd2));
            Assert.Equal(0, ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)createCmd1)[3])(createCmd1, 0, &iidCmdText, &cmd1));
            Assert.Equal(0, ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)createCmd2)[3])(createCmd2, 0, &iidCmdText, &cmd2));

            // Warm Session 2's PlanCache
            fixed (char* pSel = "SELECT ID, V FROM T")
            {
                Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, char*, int>)(*(nint**)cmd2)[7])(cmd2, &dialect, pSel));
            }
            long ra = -1;
            nint rs = 0;
            Assert.Equal(0, ((delegate* unmanaged<nint, nint, Guid*, DbParams*, long*, nint*, int>)(*(nint**)cmd2)[4])(cmd2, 0, &iidRowset, null, &ra, &rs));
            OleDbRelease(rs);
            Assert.Equal(1, s2.PlanCache.Count);
            long s2GenBefore = s2.PlanCache.CurrentSchemaGeneration;

            // Execute DDL on Session 1 -> MUST invalidate Session 2's PlanCache as well as Session 1's!
            fixed (char* pDdl = "CREATE INDEX IX_Sibling_V ON T (V)")
            {
                Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, char*, int>)(*(nint**)cmd1)[7])(cmd1, &dialect, pDdl));
            }
            Assert.Equal(0, ((delegate* unmanaged<nint, nint, Guid*, DbParams*, long*, nint*, int>)(*(nint**)cmd1)[4])(cmd1, 0, &iidNull, null, &ra, null));

            Assert.True(s1.PlanCache.CurrentSchemaGeneration > 1);
            Assert.True(s2.PlanCache.CurrentSchemaGeneration > s2GenBefore);
            Assert.Equal(0, s2.PlanCache.Count);
        }
        finally
        {
            OleDbRelease(cmd2);
            OleDbRelease(cmd1);
            OleDbRelease(createCmd2);
            OleDbRelease(createCmd1);
            OleDbRelease(sess2Unk);
            OleDbRelease(sess1Unk);
            OleDbRelease(createSess);
            OleDbRelease(dbInit);
            OleDbRelease(dbProps);
            OleDbRelease(dsUnk);
        }
    }

    // --- Raw OLE DB vtable helpers ---

    private static int OleDbQi(nint unk, Guid iid, out nint ppv)
    {
        nint res = 0;
        int hr = ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)unk)[0])(unk, &iid, &res);
        ppv = res;
        return hr;
    }

    private static void OleDbRelease(nint unk)
    {
        if (unk != 0)
        {
            _ = ((delegate* unmanaged<nint, uint>)(*(nint**)unk)[2])(unk);
        }
    }
}
