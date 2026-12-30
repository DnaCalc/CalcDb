using System.Runtime.InteropServices;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Host;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Foundation;
using CalcDb.Sql;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Specialization;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave W224B Track A tests (<c>W-08</c>, <c>W-14</c>, <c>II-11</c>, <c>II-12</c>, <c>II-15</c>;
/// <c>v1.3.1-master-plan.md</c> §4.2 <c>Perf-6</c>/<c>Perf-7</c>, <c>w14b-remote-handoff.md</c> §4.2):
/// <list type="bullet">
/// <item><b>Perf-6:</b> On-demand 64 MiB <see cref="SqlExecutionOptions"/> (<c>OnDemandSpillOnly = true</c>) +
/// <see cref="LazySqlTempStore"/> / <see cref="TempFileSqlTempStore"/> wired into DAO <c>SelectRoute.OpenCursor</c>
/// and <c>QueryDef.Fields</c>: creates 0 temp files on resident queries, spills &amp; cleans up temp files cleanly
/// under tight budgets, and disposes <see cref="LazySqlTempStore"/> on both close and open-failure paths.</item>
/// <item><b>Perf-7:</b> Session-scoped <see cref="ComDatabaseSession.PlanCache"/> (<see cref="PreparedPlanCache"/>)
/// exposed at transaction depth 0 (and bypassed at depth &gt; 0 or with host functions), direct cached execution in
/// saved and temporary <c>QueryDef.OpenRecordset()</c> (&gt; 95% cache hit rate on 100-iter parameterized loop,
/// live parameterized <c>IndexSeek</c> <c>K-PLAN</c>, ref-counted <c>PlanRef</c> preserving concurrent recordsets
/// across close/invalidation, and automatic DDL / <c>QueryDef.SQL</c> invalidation).</item>
/// <item><b>Perf-4 (<c>ReadBatch</c> / <c>TryReadCurrentRow</c>):</b> Bulk <see cref="SelectCursor.ReadBatch"/> +
/// chunk-boundary <see cref="SelectCursor.TryReadCurrentRow"/> wired into <c>SelectRecordset.GetRows</c> with
/// multi-type parity (<c>Long</c>, <c>Double</c>, <c>Currency</c>, <c>Date</c>, <c>Text</c>, <c>Null</c>,
/// <c>Decimal</c>, <c>Binary</c>, <c>Guid</c>, <c>OLE</c>), partial-row error cleanup (zero BSTR leaks),
/// covering-index scans, and <c>CUR-POP</c> snapshot isolation preserved.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave224DaoPerf6Perf7Tests : ComManagedTestBase
{
    private const int DbFailOnError = 128;

    // =========================================================================
    // 1. Perf-6: On-demand 64 MiB spill options, zero resident temp files,
    //    real spill + cleanup, and zero leaks on close & open failure
    // =========================================================================

    [Fact]
    public void Perf6_Dao_SelectRecordset_uses_on_demand_64MiB_budget_creates_zero_temp_files_and_disposes_on_close_and_error()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE Items (ID LONG CONSTRAINT PK_Items PRIMARY KEY, Cat LONG, Label TEXT(30))", DbFailOnError));
            for (int i = 1; i <= 40; i++)
            {
                Ok(Method(db, "Execute", $"INSERT INTO Items VALUES ({i}, {i % 5}, 'Item-{i}')", DbFailOnError));
            }

            List<SqlExecutionOptions> observed = [];
            db.Session.OnExecutionOptionsCreatedForTest = observed.Add;

            // Resident ordered + grouped query: must use 64 MiB OnDemandSpillOnly and materialize 0 temp files.
            SelectRecordsetObject rs = Recover<SelectRecordsetObject>(
                Ok(Method(db, "OpenRecordset", "SELECT Cat, Count(*) AS Cnt FROM Items GROUP BY Cat ORDER BY Cat", DbOpenSnapshot)));
            Assert.Single(observed);
            SqlExecutionOptions opts = observed[0];
            Assert.True(opts.OnDemandSpillOnly);
            Assert.NotNull(opts.Budget);
            Assert.Equal(SqlExecutionOptions.DefaultOnDemandBudgetBytes, opts.Budget!.OrdinaryLimitBytes);
            Assert.Same(db.Session.PlanCache, opts.PlanCache);
            LazySqlTempStore lazyStore = Assert.IsType<LazySqlTempStore>(opts.TempStore);
            Assert.False(lazyStore.IsMaterialized);

            using (OwnedVariant grid = TakeArray(Ok(Method(rs, "GetRows", 10))))
            {
                Assert.Equal([(0, 2), (0, 5)], SafeArrays.Shape(grid.Pointer->Pointer));
            }
            Assert.False(lazyStore.IsMaterialized);

            Ok(Method(rs, "Close"));
            // TempStore must be disposed after Close so subsequent registration throws ObjectDisposedException.
            Assert.Throws<ObjectDisposedException>(() => lazyStore.RegisterFile("post-close-check"));

            // Open-failure path (missing parameter -> DAO 3061): LazySqlTempStore must STILL be disposed immediately,
            // and PlanCache MUST NOT be populated by an Open-phase failure (Gate 4 M-2)!
            observed.Clear();
            int cacheCountBeforeFail = db.Session.PlanCache.Count;
            CallResult failedOpen = Method(db, "OpenRecordset", "PARAMETERS pCat Long; SELECT ID FROM Items WHERE Cat = pCat", DbOpenSnapshot);
            Assert.NotNull(failedOpen.Failure);
            Assert.Equal(3061, failedOpen.Failure!.Number);
            Assert.Equal(cacheCountBeforeFail, db.Session.PlanCache.Count);
            Assert.Single(observed);
            LazySqlTempStore failedStore = Assert.IsType<LazySqlTempStore>(observed[0].TempStore);
            Assert.False(failedStore.IsMaterialized);
            Assert.Throws<ObjectDisposedException>(() => failedStore.RegisterFile("post-fail-check"));
        }
        finally
        {
            db.Session.OnExecutionOptionsCreatedForTest = null;
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void Perf6_Requery_and_Clone_dispose_and_replace_LazySqlTempStore_cleanly()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG)", DbFailOnError));
            Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 10)", DbFailOnError));
            Ok(Method(db, "Execute", "INSERT INTO T VALUES (2, 20)", DbFailOnError));

            List<LazySqlTempStore> stores = [];
            db.Session.OnExecutionOptionsCreatedForTest = opts =>
            {
                if (opts.TempStore is LazySqlTempStore lazy)
                {
                    stores.Add(lazy);
                }
            };

            SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, V FROM T ORDER BY ID", DbOpenDynaset)));
            Assert.Single(stores);
            LazySqlTempStore storeOpen = stores[0];

            // Clone allocates its own LazySqlTempStore and disposes it independently when the clone closes.
            SelectRecordsetObject clone = Recover<SelectRecordsetObject>(Ok(Method(rs, "Clone")));
            Assert.Equal(2, stores.Count);
            LazySqlTempStore storeClone = stores[1];
            Assert.NotSame(storeOpen, storeClone);

            Ok(Method(clone, "Close"));
            Assert.Throws<ObjectDisposedException>(() => storeClone.RegisterFile("post-clone-close"));

            // Requery replaces and disposes the prior LazySqlTempStore immediately.
            Ok(Method(rs, "Requery"));
            Assert.Equal(3, stores.Count);
            LazySqlTempStore storeAfterRequery = stores[2];
            Assert.Throws<ObjectDisposedException>(() => storeOpen.RegisterFile("post-requery"));

            Ok(Method(rs, "Close"));
            Assert.Throws<ObjectDisposedException>(() => storeAfterRequery.RegisterFile("post-rs-close"));
        }
        finally
        {
            db.Session.OnExecutionOptionsCreatedForTest = null;
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void Perf6_Dao_SelectRecordset_spills_to_TempFileSqlTempStore_under_tight_budget_and_cleans_up_files_on_close()
    {
        string path = TempPath(".accdb");
        string spillDir = Path.Combine(Path.GetTempPath(), $"calcdb-w224b-spill-{Guid.NewGuid():N}");
        Directory.CreateDirectory(spillDir);
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE BigSort (ID LONG CONSTRAINT PK_BigSort PRIMARY KEY, Payload TEXT(200))", DbFailOnError));
            Ok(Method(db, "Execute", "CREATE TABLE H10 (N LONG CONSTRAINT PK_H10 PRIMARY KEY)", DbFailOnError));
            for (int n = 0; n < 10; n++)
            {
                Ok(Method(db, "Execute", $"INSERT INTO H10 VALUES ({n})", DbFailOnError));
            }
            string pad = new('X', 150);
            Ok(Method(db, "Execute",
                $"INSERT INTO BigSort (ID, Payload) " +
                $"SELECT a.N * 100 + b.N * 10 + c.N + 1, '{pad}-' & CStr(a.N * 100 + b.N * 10 + c.N + 1) " +
                $"FROM H10 AS a, H10 AS b, H10 AS c WHERE a.N < 3",
                DbFailOnError));

            LazySqlTempStore? capturedStore = null;
            db.Session.OnDemandSpillBudgetBytesForTest = 2048;
            db.Session.SqlTempStoreFactoryForTest = () => new TempFileSqlTempStore(spillDir);
            db.Session.OnExecutionOptionsCreatedForTest = opts => capturedStore = opts.TempStore as LazySqlTempStore;

            // ORDER BY non-indexed Payload across 300 wide rows (~90 KB) overflows 2 KiB resident budget -> real disk spill!
            SelectRecordsetObject rs = Recover<SelectRecordsetObject>(
                Ok(Method(db, "OpenRecordset", "SELECT ID, Payload FROM BigSort ORDER BY Payload DESC", DbOpenSnapshot)));
            Assert.NotNull(capturedStore);
            Assert.True(capturedStore!.IsMaterialized);

            using (OwnedVariant grid = TakeArray(Ok(Method(rs, "GetRows", 300))))
            {
                Assert.Equal([(0, 2), (0, 300)], SafeArrays.Shape(grid.Pointer->Pointer));
                NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(grid.Pointer->Pointer, 0, 0);
                string firstPayload = Marshal.PtrToStringBSTR(basePtr[1].Pointer);
                string lastPayload = Marshal.PtrToStringBSTR(basePtr[(299 * 2) + 1].Pointer);
                Assert.True(string.Compare(firstPayload, lastPayload, StringComparison.OrdinalIgnoreCase) > 0);
            }

            Ok(Method(rs, "Close"));
            Assert.Throws<ObjectDisposedException>(() => capturedStore.RegisterFile("post-spill-close"));
            Assert.Empty(Directory.GetFiles(spillDir));
        }
        finally
        {
            db.Session.OnDemandSpillBudgetBytesForTest = null;
            db.Session.SqlTempStoreFactoryForTest = null;
            db.Session.OnExecutionOptionsCreatedForTest = null;
            Ok(Method(db, "Close"));
            if (Directory.Exists(spillDir))
            {
                Directory.Delete(spillDir, recursive: true);
            }
        }
    }

    // =========================================================================
    // 2. Perf-7: PreparedPlanCache & QueryDef.OpenRecordset() direct execution
    // =========================================================================

    [Fact]
    public void Perf7_Saved_and_Temporary_QueryDef_100_iter_param_loop_hits_PlanCache_99_percent_uses_IndexSeek_and_preserves_concurrent_recordsets()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE Lookup (ID LONG CONSTRAINT PK_Lookup PRIMARY KEY, Val LONG, Tag TEXT(24))", DbFailOnError));
            for (int i = 1; i <= 120; i++)
            {
                Ok(Method(db, "Execute", $"INSERT INTO Lookup VALUES ({i}, {i * 10}, 'Tag-{i}')", DbFailOnError));
            }

            // Create saved parameterized QueryDef.
            const string paramSql = "PARAMETERS pId Long; SELECT ID, Val, Tag FROM Lookup WHERE ID = pId";
            QueryDefObject savedQdf = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "QById", paramSql)));

            PreparedPlanCache cache = db.Session.PlanCache;
            long hitsBefore = cache.Hits;
            long missesBefore = cache.Misses;

            // 100-iteration parameterized loop on saved QueryDef -> 1 miss + 99 hits (99% hit rate!) + IndexSeek K-PLAN.
            BoundSelect? firstPlan = null;
            bool sawIndexSeek = false;
            for (int i = 1; i <= 100; i++)
            {
                DispatchObject ps = Recover<DispatchObject>(Ok(Get(savedQdf, "Parameters")));
                DispatchObject p0 = Item(ps, "pId");
                Ok(Put(p0, "Value", i));
                SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(savedQdf, "OpenRecordset", DbOpenSnapshot)));
                if (firstPlan is null)
                {
                    firstPlan = rs.Plan;
                    PhysicalPlan? phys = rs.Cursor.InstalledPhysicalPlan;
                    Assert.NotNull(phys);
                    InstalledPlanDiagnostic diag = rs.Cursor.CaptureInstalledPlanDiagnostic();
                    Assert.True(diag.HasExecuted);
                    sawIndexSeek = ContainsOperatorKind(phys!.Root, PhysicalOperatorKind.IndexSeek);
                }
                else
                {
                    // Every iteration reuses the exact same BoundSelect without re-rendering/re-parsing/re-binding!
                    Assert.Same(firstPlan, rs.Plan);
                }

                using (OwnedVariant grid = TakeArray(Ok(Method(rs, "GetRows", 5))))
                {
                    Assert.Equal([(0, 3), (0, 1)], SafeArrays.Shape(grid.Pointer->Pointer));
                    NativeVariant* ptr = (NativeVariant*)SafeArrays.ElementPointer(grid.Pointer->Pointer, 0, 0);
                    Assert.Equal(i, (int)ptr[0].Int64);
                    Assert.Equal(i * 10, (int)ptr[1].Int64);
                    Assert.Equal($"Tag-{i}", Marshal.PtrToStringBSTR(ptr[2].Pointer));
                }
                Ok(Method(rs, "Close"));
            }

            Assert.True(sawIndexSeek, "Parameterized WHERE ID = pId must execute via IndexSeek in live K-PLAN.");
            Assert.Equal(missesBefore + 1, cache.Misses);
            Assert.Equal(hitsBefore + 99, cache.Hits);

            // Concurrent open recordsets from the SAME QueryDef must share _plan cleanly without premature disposal!
            DispatchObject paramsCol = Recover<DispatchObject>(Ok(Get(savedQdf, "Parameters")));
            DispatchObject pId = Item(paramsCol, "pId");
            Ok(Put(pId, "Value", 5));
            SelectRecordsetObject rs1 = Recover<SelectRecordsetObject>(Ok(Method(savedQdf, "OpenRecordset", DbOpenSnapshot)));
            Ok(Put(pId, "Value", 17));
            SelectRecordsetObject rs2 = Recover<SelectRecordsetObject>(Ok(Method(savedQdf, "OpenRecordset", DbOpenSnapshot)));
            Assert.Same(rs1.Plan, rs2.Plan);

            // Closing rs1 must NOT dispose rs2.Plan or savedQdf._plan.
            Assert.Equal(50, Int32Value(Ok(Get(rs1, "Collect", "Val"))));
            Ok(Method(rs1, "Close"));
            Assert.Equal(170, Int32Value(Ok(Get(rs2, "Collect", "Val"))));

            // Even mutating savedQdf.SQL while rs2 is still open must NOT dispose rs2.Plan until rs2 itself closes!
            Ok(Put(savedQdf, "SQL", "PARAMETERS pId Long; SELECT ID, Val * 2 AS Val2 FROM Lookup WHERE ID = pId"));
            Assert.Equal("Tag-17", TextValue(Ok(Get(rs2, "Collect", "Tag"))));
            Ok(Method(rs2, "Close"));

            // Temporary QueryDef 100-iteration parameterized loop also hits PlanCache >= 99 times & reuses BoundSelect.
            QueryDefObject tempQdf = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS pId Long; SELECT ID, Val FROM Lookup WHERE ID = pId")));
            long tempHitsBefore = cache.Hits;
            long tempMissesBefore = cache.Misses;
            BoundSelect? tempPlan = null;
            for (int i = 1; i <= 100; i++)
            {
                DispatchObject tps = Recover<DispatchObject>(Ok(Get(tempQdf, "Parameters")));
                DispatchObject tp0 = Item(tps, 0);
                Ok(Put(tp0, "Value", i));
                SelectRecordsetObject trs = Recover<SelectRecordsetObject>(Ok(Method(tempQdf, "OpenRecordset", DbOpenSnapshot)));
                tempPlan ??= trs.Plan;
                Assert.Same(tempPlan, trs.Plan);
                Assert.Equal(i * 10, Int32Value(Ok(Get(trs, "Collect", "Val"))));
                Ok(Method(trs, "Close"));
            }
            Assert.Equal(tempMissesBefore + 1, cache.Misses);
            Assert.Equal(tempHitsBefore + 99, cache.Hits);
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void Perf7_PlanCache_invalidates_on_DDL_and_bypasses_transactions_and_host_functions()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, A LONG)", DbFailOnError));
            Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 10)", DbFailOnError));
            Ok(Method(db, "Execute", "INSERT INTO T VALUES (2, 20)", DbFailOnError));

            PreparedPlanCache cache = db.Session.PlanCache;
            Assert.Same(cache, db.Sql.PlanCache);

            // Ad-hoc db.OpenRecordset populates & hits PlanCache automatically.
            long hits0 = cache.Hits;
            long misses0 = cache.Misses;
            for (int i = 0; i < 5; i++)
            {
                SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, A FROM T ORDER BY ID", DbOpenSnapshot)));
                Assert.Equal(10, Int32Value(Ok(Get(rs, "Collect", "A"))));
                Ok(Method(rs, "Close"));
            }
            Assert.Equal(misses0 + 1, cache.Misses);
            Assert.Equal(hits0 + 4, cache.Hits);
            Assert.True(cache.Count >= 1);

            // ALTER TABLE invalidates PlanCache and advances schema generation.
            long genBeforeAlter = cache.CurrentSchemaGeneration;
            Ok(Method(db, "Execute", "ALTER TABLE T ADD COLUMN B LONG", DbFailOnError));
            Assert.True(cache.CurrentSchemaGeneration > genBeforeAlter);
            Assert.Equal(0, cache.Count);

            // Populate cache again, then CREATE INDEX must invalidate PlanCache.
            SelectRecordsetObject rsPreIdx = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, A FROM T WHERE A = 20", DbOpenSnapshot)));
            Ok(Method(rsPreIdx, "Close"));
            Assert.True(cache.Count >= 1);
            long genBeforeIdx = cache.CurrentSchemaGeneration;
            Ok(Method(db, "Execute", "CREATE INDEX IX_T_A ON T (A)", DbFailOnError));
            Assert.True(cache.CurrentSchemaGeneration > genBeforeIdx);
            Assert.Equal(0, cache.Count);

            // Inside an explicit transaction (Depth > 0), DatabaseSql.PlanCache MUST be null and never pollute PlanCache!
            long hitsBeforeTxn = cache.Hits;
            long missesBeforeTxn = cache.Misses;
            Ok(Method(db.Workspace, "BeginTrans"));
            try
            {
                Assert.Null(db.Sql.PlanCache);
                SelectRecordsetObject rsTxn = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, A FROM T ORDER BY ID", DbOpenSnapshot)));
                Assert.Equal(10, Int32Value(Ok(Get(rsTxn, "Collect", "A"))));
                Ok(Method(rsTxn, "Close"));
                Assert.Equal(hitsBeforeTxn, cache.Hits);
                Assert.Equal(missesBeforeTxn, cache.Misses);
                Assert.Equal(0, cache.Count);
            }
            finally
            {
                Ok(Method(db.Workspace, "Rollback"));
            }
            Assert.Same(cache, db.Sql.PlanCache);

            // Host-bound queries (EffectiveHostContext != null) MUST NEVER be admitted to PlanCache!
            using var hostSession = new ComHostExtensionSession(HostExpressionRoute.OptInDnaHost);
            using var doubleInvoker = new DoubleValInvokerOwner();
            hostSession.Registry.Register(new FunctionRegistration
            {
                CanonicalName = "DoubleValW224B",
                ProviderIdentity = "W224B.Host",
                SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                ArgumentContracts = [ArgumentContract.ByValVariant("x", 0)],
                ResultContract = new ResultContract(VarType.I4),
                PolicyCapabilityIdentity = "dna.host.w224b.doubleval",
                InvokerOwner = doubleInvoker,
            });
            hostSession.PolicyPublisher.GrantCapability("dna.host.w224b.doubleval");
            db.AttachHostExtension(hostSession);
            SelectRecordsetObject rsHost = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, DoubleValW224B(A) AS D FROM T ORDER BY ID", DbOpenSnapshot)));
            Assert.Equal(20, Int32Value(Ok(Get(rsHost, "Collect", "D"))));
            Ok(Method(rsHost, "Close"));
            Assert.Equal(0, cache.Count);

            // DROP TABLE invalidates PlanCache cleanly (re-populate via a fresh non-host handle sharing the DB first).
            db.HostContext = null;
            SelectRecordsetObject rsPreDrop = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID FROM T", DbOpenSnapshot)));
            Ok(Method(rsPreDrop, "Close"));
            Assert.True(cache.Count >= 1);
            long genBeforeDrop = cache.CurrentSchemaGeneration;
            Ok(Method(db, "Execute", "DROP TABLE T", DbFailOnError));
            Assert.True(cache.CurrentSchemaGeneration > genBeforeDrop);
            Assert.Equal(0, cache.Count);
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void Perf7_Deferred_DAO_DDL_invalidates_PlanCache_and_QueryDef_final_release_preserves_open_recordset()
    {
        string path = TempPath(".accdb");
        DatabaseObject seedDb = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(seedDb, "Close"));
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE DefT (ID LONG CONSTRAINT PK_DefT PRIMARY KEY, A LONG, B LONG)", DbFailOnError));
            Ok(Method(db, "Execute", "INSERT INTO DefT VALUES (1, 10, 100)", DbFailOnError));

            PreparedPlanCache cache = db.Session.PlanCache;

            // Populate PlanCache with SELECT * FROM DefT.
            SelectRecordsetObject rs0 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM DefT ORDER BY ID", DbOpenSnapshot)));
            Assert.Equal(3, rs0.Cursor.Columns.Count);
            Ok(Method(rs0, "Close"));
            Assert.True(cache.Count >= 1);

            // Gate 4 B-1: Deferred DAO TableDef.Fields.Delete must invalidate PlanCache so next SELECT * sees 2 columns!
            long genBeforeDeleteField = cache.CurrentSchemaGeneration;
            DispatchObject tdefs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
            DispatchObject tdef = Item(tdefs, "DefT");
            DispatchObject tdefFields = Recover<DispatchObject>(Ok(Get(tdef, "Fields")));
            Ok(Method(tdefFields, "Delete", "B"));
            Assert.True(cache.CurrentSchemaGeneration > genBeforeDeleteField);
            Assert.Equal(0, cache.Count);

            SelectRecordsetObject rs1 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM DefT ORDER BY ID", DbOpenSnapshot)));
            Assert.Equal(2, rs1.Cursor.Columns.Count);
            Ok(Method(rs1, "Close"));

            // QueryDef final release while a recordset opened from it is STILL open must keep Plan alive until rs closes!
            CallResult qdfRes = Method(db, "CreateQueryDef", "", "PARAMETERS pId Long; SELECT ID, A FROM DefT WHERE ID = pId");
            Assert.Null(qdfRes.Failure);
            nint qdfDisp = TakeDispatchOwned(qdfRes);
            QueryDefObject tempQdf = ComObject.Recover<QueryDefObject>(qdfDisp);
            nint paramsDisp = TakeDispatchOwned(Ok(Get(tempQdf, "Parameters")));
            DispatchObject qParams = ComObject.Recover<DispatchObject>(paramsDisp);
            nint p0Disp = TakeDispatchOwned(Ok(Get(qParams, "Item", 0)));
            DispatchObject p0 = ComObject.Recover<DispatchObject>(p0Disp);
            Ok(Put(p0, "Value", 1));
            SelectRecordsetObject openRs = Recover<SelectRecordsetObject>(Ok(Method(tempQdf, "OpenRecordset", DbOpenSnapshot)));
            // Release all COM references to p0, qParams, and tempQdf so OnFinalRelease -> ResetPlan runs while openRs is alive.
            Marshal.Release(p0Disp);
            Marshal.Release(paramsDisp);
            Marshal.Release(qdfDisp);
            Assert.True(tempQdf.IsReleased);
            // openRs must STILL read cleanly from its ref-counted BoundSelect!
            Assert.Equal(10, Int32Value(Ok(Get(openRs, "Collect", "A"))));
            Ok(Method(openRs, "Close"));
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    // =========================================================================
    // 3. Perf-4: SelectCursor.ReadBatch / TryReadCurrentRow in DAO GetRows
    // =========================================================================

    [Fact]
    public void Perf4_ReadBatch_wide_multi_type_GetRows_parity_across_chunks_expressions_and_covering_index()
    {
        string path = TempPath(".accdb");
        DatabaseObject seedDb = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(seedDb, "Close"));
        ExecuteAdoDdl(path,
            "CREATE TABLE Wide (" +
            "ID LONG CONSTRAINT PK_Wide PRIMARY KEY, " +
            "Dbl DOUBLE, " +
            "Cur CURRENCY, " +
            "Dt DATETIME, " +
            "Txt TEXT(40), " +
            "NullCol TEXT(20), " +
            "DecCol DECIMAL(10, 2), " +
            "BinCol BINARY(4), " +
            "GuidCol UNIQUEIDENTIFIER, " +
            "OleCol LONGBINARY)");

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        try
        {
            // Insert 260 rows (> 2,048 cells across 11 projected columns -> forces multiple DaoGetRowsBuffer chunks AND
            // chunk-boundary TryReadCurrentRow handoff!).
            Guid g0 = new("11223344-5566-7788-99AA-BBCCDDEEFF00");
            RecordsetObject tbl = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "Wide", DbOpenTable)));
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(tbl, "Fields")));
            for (int i = 1; i <= 260; i++)
            {
                Ok(Method(tbl, "AddNew"));
                Ok(Put(Item(flds, "ID"), "Value", i));
                Ok(Put(Item(flds, "Dbl"), "Value", i * 1.25d));
                Ok(Put(Item(flds, "Cur"), "Value", i * 3.50d));
                Ok(Put(Item(flds, "Dt"), "Value", $"2026-01-{(i % 28) + 1:00}"));
                Ok(Put(Item(flds, "Txt"), "Value", $"Row-{i}"));
                if (i % 2 == 0)
                {
                    Ok(Put(Item(flds, "NullCol"), "Value", $"NotNull-{i}"));
                }
                Ok(Put(Item(flds, "DecCol"), "Value", i + 0.75d));
                Ok(Put(Item(flds, "BinCol"), "Value", new byte[] { (byte)(i & 0xFF), 0xAB, 0xCD, 0xEF }));
                byte[] gBytes = g0.ToByteArray();
                gBytes[0] = (byte)(i & 0xFF);
                Ok(Put(Item(flds, "GuidCol"), "Value", new Guid(gBytes).ToString("B")));
                if (i % 3 == 0)
                {
                    Ok(Put(Item(flds, "OleCol"), "Value", new byte[] { 1, 2, (byte)(i & 0xFF) }));
                }
                Ok(Method(tbl, "Update"));
            }
            Ok(Method(tbl, "Close"));

            // Expression column (ID + 1000 AS ExprId) routes GetRows through canUseCursorBulkPath (ReadBatch + TryReadCurrentRow)!
            const string wideSql =
                "SELECT ID, Dbl, Cur, Dt, Txt, NullCol, DecCol, BinCol, GuidCol, OleCol, ID + 1000 AS ExprId " +
                "FROM Wide ORDER BY ID";

            SelectRecordsetObject rsBulk = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", wideSql, DbOpenSnapshot)));
            SelectRecordsetObject rsCell = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", wideSql, DbOpenSnapshot)));
            try
            {
                using OwnedVariant grid = TakeArray(Ok(Method(rsBulk, "GetRows", 260)));
                Assert.Equal([(0, 11), (0, 260)], SafeArrays.Shape(grid.Pointer->Pointer));
                Assert.True(BoolValue(Ok(Get(rsBulk, "EOF"))));

                NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(grid.Pointer->Pointer, 0, 0);
                for (int r = 0; r < 260; r++)
                {
                    for (int c = 0; c < 11; c++)
                    {
                        NativeVariant bulkCell = basePtr[(r * 11) + c];
                        CallResult cellRes = SelectFieldObject.ReadValue(rsCell, c, fromGetRows: false);
                        Assert.Null(cellRes.Failure);
                        NativeVariant expected = DaoFieldValueCodec.TakeCell(cellRes);
                        try
                        {
                            AssertVariantsEqual(expected, bulkCell, $"row={r}, col={c}");
                        }
                        finally
                        {
                            DaoFieldValueCodec.ClearVariant(ref expected);
                        }
                    }
                    Ok(Method(rsCell, "MoveNext"));
                }

                // Explicitly verify all 10 multi-type VarTypes on row 2 (ID=3) & row 1 (ID=2):
                NativeVariant* row2 = basePtr + (2 * 11);
                Assert.Equal((ushort)VarType.I4, row2[0].Vt);
                Assert.Equal((ushort)VarType.R8, row2[1].Vt);
                Assert.Equal((ushort)VarType.Currency, row2[2].Vt);
                Assert.Equal((ushort)VarType.Date, row2[3].Vt);
                Assert.Equal((ushort)VarType.Bstr, row2[4].Vt);
                Assert.Equal((ushort)VarType.Null, row2[5].Vt);
                Assert.Equal((ushort)VarType.Decimal, row2[6].Vt);
                Assert.Equal((ushort)(VarType.Array | VarType.UI1), row2[7].Vt);
                Assert.Equal((ushort)VarType.Bstr, row2[8].Vt);
                Assert.StartsWith("{", Marshal.PtrToStringBSTR(row2[8].Pointer));
                Assert.Equal((ushort)(VarType.Array | VarType.UI1), row2[9].Vt);
                Assert.Equal((ushort)VarType.I4, row2[10].Vt);
                Assert.Equal(1003, (int)row2[10].Int64);
            }
            finally
            {
                Ok(Method(rsBulk, "Close"));
                Ok(Method(rsCell, "Close"));
            }

            // Covering-index scan (SELECT ID FROM Wide ORDER BY ID) routes through ReadBatch cleanly.
            SelectRecordsetObject rsCov = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID FROM Wide ORDER BY ID", DbOpenSnapshot)));
            try
            {
                using OwnedVariant covGrid = TakeArray(Ok(Method(rsCov, "GetRows", 260)));
                Assert.Equal([(0, 1), (0, 260)], SafeArrays.Shape(covGrid.Pointer->Pointer));
                NativeVariant* covPtr = (NativeVariant*)SafeArrays.ElementPointer(covGrid.Pointer->Pointer, 0, 0);
                Assert.Equal(1, (int)covPtr[0].Int64);
                Assert.Equal(260, (int)covPtr[259].Int64);
            }
            finally
            {
                Ok(Method(rsCov, "Close"));
            }
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void Perf4_ReadBatch_partial_row_error_cleanup_and_CUR_POP_snapshot_isolation()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE ErrT (ID LONG CONSTRAINT PK_ErrT PRIMARY KEY, Txt TEXT(40))", DbFailOnError));
            for (int i = 1; i <= 25; i++)
            {
                Ok(Method(db, "Execute", $"INSERT INTO ErrT VALUES ({i}, 'BstrPayload-{i}')", DbFailOnError));
            }

            // Row 15 fails projection (1 / 0) AFTER Txt (BSTR) has already been decoded on row 15:
            // ReadBatch/TryReadCurrentRow must clear row 15's partial BSTR and stop cleanly with rows 1..14!
            SelectRecordsetObject rsMidErr = Recover<SelectRecordsetObject>(
                Ok(Method(db, "OpenRecordset", "SELECT Txt, IIf(ID = 15, 1 / 0, ID) AS Calc FROM ErrT ORDER BY ID", DbOpenSnapshot)));
            try
            {
                using OwnedVariant grid = TakeArray(Ok(Method(rsMidErr, "GetRows", 25)));
                Assert.Equal([(0, 2), (0, 14)], SafeArrays.Shape(grid.Pointer->Pointer));
                NativeVariant* ptr = (NativeVariant*)SafeArrays.ElementPointer(grid.Pointer->Pointer, 0, 0);
                Assert.Equal("BstrPayload-1", Marshal.PtrToStringBSTR(ptr[0].Pointer));
                Assert.Equal("BstrPayload-14", Marshal.PtrToStringBSTR(ptr[(13 * 2) + 0].Pointer));
                Assert.False(BoolValue(Ok(Get(rsMidErr, "EOF"))));
            }
            finally
            {
                Ok(Method(rsMidErr, "Close"));
            }

            // Row-0 failure returns degenerate [0+0, 0+2] with zero BSTR leaks.
            SelectRecordsetObject rsRow0Err = Recover<SelectRecordsetObject>(
                Ok(Method(db, "OpenRecordset", "SELECT Txt, IIf(ID = 1, 1 / 0, ID) AS Calc FROM ErrT ORDER BY ID", DbOpenSnapshot)));
            try
            {
                using OwnedVariant grid = TakeArray(Ok(Method(rsRow0Err, "GetRows", 10)));
                Assert.Equal([(0, 0), (0, 2)], SafeArrays.Shape(grid.Pointer->Pointer));
                Assert.False(BoolValue(Ok(Get(rsRow0Err, "EOF"))));
            }
            finally
            {
                Ok(Method(rsRow0Err, "Close"));
            }

            // CUR-POP lazy unordered snapshot isolation with expression column: GetRows MUST preserve chunk-1 pre-update values!
            Ok(Method(db, "Execute", "CREATE TABLE PopIso (ID LONG CONSTRAINT PK_PopIso PRIMARY KEY, V LONG)", DbFailOnError));
            Ok(Method(db, "Execute", "CREATE TABLE H10 (N LONG CONSTRAINT PK_H10 PRIMARY KEY)", DbFailOnError));
            for (int n = 0; n < 10; n++)
            {
                Ok(Method(db, "Execute", $"INSERT INTO H10 VALUES ({n})", DbFailOnError));
            }
            Ok(Method(db, "Execute",
                "INSERT INTO PopIso (ID, V) SELECT a.N * 100 + b.N * 10 + c.N + 1, a.N * 100 + b.N * 10 + c.N + 1 " +
                "FROM H10 AS a, H10 AS b, H10 AS c WHERE a.N < 6",
                DbFailOnError));

            SelectRecordsetObject rsIso = Recover<SelectRecordsetObject>(
                Ok(Method(db, "OpenRecordset", "SELECT ID, V + 0 AS VExpr FROM PopIso", DbOpenSnapshot)));
            try
            {
                // Populate chunk 1 ([0, 501)) before updating base table.
                Ok(Method(rsIso, "MoveNext"));
                Assert.Equal(501, Int32Value(Ok(Get(rsIso, "RecordCount"))));

                Ok(Method(db, "Execute", "UPDATE PopIso SET V = V + 50000", DbFailOnError));

                // Rewind to row 0 and GetRows all 600 rows: chunk 1 keeps pre-update values, chunk 2 sees post-update values!
                Ok(Method(rsIso, "MoveFirst"));
                using OwnedVariant grid = TakeArray(Ok(Method(rsIso, "GetRows", 600)));
                Assert.Equal([(0, 2), (0, 600)], SafeArrays.Shape(grid.Pointer->Pointer));
                NativeVariant* ptr = (NativeVariant*)SafeArrays.ElementPointer(grid.Pointer->Pointer, 0, 0);
                int id0 = (int)ptr[0].Int64;
                int v0 = (int)ptr[1].Int64;
                Assert.Equal(id0, v0);
                int id550 = (int)ptr[(550 * 2) + 0].Int64;
                int v550 = (int)ptr[(550 * 2) + 1].Int64;
                Assert.Equal(id550 + 50000, v550);
            }
            finally
            {
                Ok(Method(rsIso, "Close"));
            }
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private void ExecuteAdoDdl(string dbPath, string ddl)
    {
        var cn = OpenAceConnection(dbPath);
        try
        {
            Ok(Method(cn, "Execute", ddl));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    private static nint TakeDispatchOwned(CallResult result)
    {
        Assert.Null(result.Failure);
        if (result.HasScalar)
        {
            Assert.Equal((ushort)VarType.Dispatch, result.Scalar.Vt);
            Assert.NotEqual(0, result.Scalar.Pointer);
            return result.Scalar.Pointer;
        }
        Assert.NotNull(result.Value);
        using OwnedVariant owned = result.Value!;
        NativeVariant transferred = default;
        owned.TransferTo(&transferred);
        Assert.Equal((ushort)VarType.Dispatch, transferred.Vt);
        Assert.NotEqual(0, transferred.Pointer);
        return transferred.Pointer;
    }

    private static OwnedVariant TakeArray(CallResult result)
    {
        Assert.Null(result.Failure);
        Assert.NotNull(result.Value);
        return result.Value!;
    }

    private static bool ContainsOperatorKind(PhysicalPlanNode node, PhysicalOperatorKind kind)
    {
        if (node.Kind == kind)
        {
            return true;
        }
        for (int i = 0; i < node.Children.Length; i++)
        {
            if (ContainsOperatorKind(node.Children[i], kind))
            {
                return true;
            }
        }
        return false;
    }

    private static void AssertVariantsEqual(in NativeVariant expected, in NativeVariant actual, string context)
    {
        Assert.True(expected.Vt == actual.Vt, $"{context}: expected Vt={(VarType)expected.Vt}, actual Vt={(VarType)actual.Vt}");
        VarType vt = (VarType)expected.Vt;
        switch (vt)
        {
            case VarType.Empty:
            case VarType.Null:
                break;
            case VarType.Bool:
            case VarType.UI1:
            case VarType.I2:
            case VarType.I4:
            case VarType.I8:
            case VarType.Currency:
                Assert.True(expected.Int64 == actual.Int64, $"{context}: expected {expected.Int64}, actual {actual.Int64}");
                break;
            case VarType.R4:
            case VarType.R8:
            case VarType.Date:
                Assert.True(BitConverter.DoubleToInt64Bits(expected.Double) == BitConverter.DoubleToInt64Bits(actual.Double), $"{context}: expected {expected.Double}, actual {actual.Double}");
                break;
            case VarType.Decimal:
                NativeVariant expCopy = expected;
                NativeVariant actCopy = actual;
                Assert.True(
                    new ReadOnlySpan<byte>(&expCopy, sizeof(NativeVariant)).SequenceEqual(new ReadOnlySpan<byte>(&actCopy, sizeof(NativeVariant))),
                    $"{context}: VT_DECIMAL bytes differ");
                break;
            case VarType.Bstr:
                Assert.Equal(expected.Pointer == 0, actual.Pointer == 0);
                if (expected.Pointer != 0)
                {
                    Assert.True(Bstrs.Bytes(expected.Pointer).SequenceEqual(Bstrs.Bytes(actual.Pointer)), $"{context}: BSTR bytes differ");
                }
                break;
            case VarType.Array | VarType.UI1:
                Assert.Equal(expected.Pointer == 0, actual.Pointer == 0);
                if (expected.Pointer != 0)
                {
                    (int Lower, int Count)[] expShape = SafeArrays.Shape(expected.Pointer);
                    (int Lower, int Count)[] actShape = SafeArrays.Shape(actual.Pointer);
                    Assert.Equal(expShape, actShape);
                    if (expShape.Length == 1 && expShape[0].Count > 0)
                    {
                        var expBytes = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(expected.Pointer, expShape[0].Lower), expShape[0].Count);
                        var actBytes = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(actual.Pointer, actShape[0].Lower), actShape[0].Count);
                        Assert.True(expBytes.SequenceEqual(actBytes), $"{context}: byte array content differs");
                    }
                }
                break;
            default:
                Assert.Fail($"{context}: unexpected VarType {vt}");
                break;
        }
    }

    private sealed class DoubleValInvokerOwner : IHostInvokerOwner
    {
        public string ProviderIdentity => "W224B.Host";

        public long ProviderIncarnation => 1;

        public HostApartmentContext ApartmentContext => HostApartmentContext.Portable;

        public IHostInvokerOwner Retain() => this;

        public HostInvokeOutcome Invoke(HostInvokeRequest request)
        {
            int val = request.Arguments.Count == 1 ? (int)request.Arguments[0].ReadBorrowedVariant().Int64 : 0;
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(val * 2));
        }

        public void Dispose() { }
    }
}
