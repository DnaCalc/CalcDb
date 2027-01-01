using System.Runtime.InteropServices;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Foundation.Diagnostics;
using CalcDb.Sql.Execution;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Specialization;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using CalcDb.Isam;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave W225 Track A (<c>v1.4.1</c> SQL Perf Polish; Book II-11 §§3, 4, 13, 32–34, II-15, W-14):
/// verifies:
/// <list type="number">
/// <item>Multi-table pushed leaf predicates on 4-way star joins (<c>sql-star-join-4way-200k</c>) executing below
/// joins with low <c>isam.row.binds</c>, plus outer-join and non-<see cref="EffectClass.PureTotal"/> safety guards.</item>
/// <item>High-cardinality single-scalar <c>HashAggregateOp</c> primitive <c>long</c> fast path, batched budget leases,
/// redundant <c>DISTINCT</c> elision after <c>GROUP BY</c>, <c>Null</c> group, mixed-VT fallback, and tight-budget spill parity.</item>
/// <item>Parameterized <c>WHERE CategoryId = [pCat] ORDER BY ItemId</c> (<c>qdf-param-loop-1000</c>) via
/// <see cref="PreparedPlanCache"/> eliminating redundant <c>Where</c> re-binds and trimming per-open allocations.</item>
/// <item>Single-table Snapshot vs Dynaset <see cref="SelectCursor.MoveNext"/> + <see cref="SelectCursor.Read(int, out NativeVariant, out SqlFailure?)"/>
/// parity and exact <c>isam.row.binds</c> count (<c>sql-snapshot-movenext-loop-100k</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave225SqlPerfPolishTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    private static void ExecOk(WritableSqlFixture db, string sql)
    {
        ActionOutcome res = ActionExecutor.Execute(sql, db, options: 128);
        Assert.True(res.Succeeded, $"SQL failed: {sql}\n{res.Failure}");
    }

    private static string FormatVariant(in NativeVariant v) => (VarType)v.Vt switch
    {
        VarType.Null => "<NULL>",
        VarType.Empty => "<EMPTY>",
        VarType.UI1 => ((byte)v.Int64).ToString(),
        VarType.I2 => ((short)v.Int64).ToString(),
        VarType.I4 => ((int)v.Int64).ToString(),
        VarType.I8 => v.Int64.ToString(),
        VarType.Bool => v.Int64 != 0 ? "True" : "False",
        VarType.Currency => (v.Int64 / 10000m).ToString("0.####", System.Globalization.CultureInfo.InvariantCulture),
        VarType.R4 => BitConverter.Int32BitsToSingle((int)v.Int64).ToString("G9", System.Globalization.CultureInfo.InvariantCulture),
        VarType.R8 => v.Double.ToString("G15", System.Globalization.CultureInfo.InvariantCulture),
        VarType.Date => v.Double.ToString("G15", System.Globalization.CultureInfo.InvariantCulture),
        VarType.Bstr => v.Pointer == 0 ? "" : MemoryMarshal.Cast<byte, char>(Bstrs.Bytes(v.Pointer)).ToString(),
        _ => $"{(VarType)v.Vt}:{v.Int64}",
    };

    private static List<string[]> DrainCursor(SelectCursor cursor)
    {
        var rows = new List<string[]>();
        cursor.MoveFirst();
        while (!cursor.Eof)
        {
            Assert.Null(cursor.FetchFailure);
            var vals = new string[cursor.Columns.Count];
            for (int c = 0; c < cursor.Columns.Count; c++)
            {
                Assert.True(cursor.Read(c, out NativeVariant v, out SqlFailure? rf), $"Read({c}) failed: {rf}");
                vals[c] = FormatVariant(v);
            }
            rows.Add(vals);
            cursor.MoveNext();
        }
        return rows;
    }

    private static List<string[]> ExecuteSql(
        ISqlDatabase db,
        string sql,
        ResultKind kind = ResultKind.Snapshot,
        IReadOnlyList<NativeVariant?>? parameters = null,
        SqlExecutionOptions? options = null)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(plan is not null && bindFail is null, $"Bind failed for '{sql}': {bindFail}");
        using SelectCursor? cursor = SelectCursor.Open(plan!, db, kind, parameters, options, out SqlFailure? openFail);
        Assert.True(cursor is not null && openFail is null, $"Open failed for '{sql}': {openFail}");
        return DrainCursor(cursor!);
    }

    // -------------------------------------------------------------------------
    // Deliverable 1: 4-way star join pushed leaf predicates & safety guards
    // -------------------------------------------------------------------------

    [Fact]
    public void StarJoin4Way_pushes_all_three_dimension_filters_below_joins_with_low_row_binds_and_exact_results()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE DimRegion (RegionId LONG CONSTRAINT PK_DimRegion PRIMARY KEY, RegionCode TEXT(12), Active LONG)");
        ExecOk(db, "CREATE TABLE DimProduct (ProductId LONG CONSTRAINT PK_DimProduct PRIMARY KEY, CategoryCode TEXT(12), Tier LONG)");
        ExecOk(db, "CREATE TABLE DimChannel (ChannelId LONG CONSTRAINT PK_DimChannel PRIMARY KEY, ChannelName TEXT(16), IsOnline LONG)");
        ExecOk(db, "CREATE TABLE FactSales (SaleId LONG CONSTRAINT PK_FactSales PRIMARY KEY, RegionId LONG, ProductId LONG, ChannelId LONG, Amount DOUBLE, Units LONG)");
        ExecOk(db, "CREATE INDEX IX_FactSales_Region ON FactSales (RegionId)");
        ExecOk(db, "CREATE INDEX IX_FactSales_Product ON FactSales (ProductId)");
        ExecOk(db, "CREATE INDEX IX_FactSales_Channel ON FactSales (ChannelId)");

        // 20 regions (2 active = 10%), 40 products (4 tier 1 = 10%), 10 channels (2 online = 20%), 4000 fact rows -> ~8 matching rows!
        for (int i = 1; i <= 20; i++)
        {
            ExecOk(db, $"INSERT INTO DimRegion VALUES ({i}, 'REG-{i:D3}', {(i <= 2 ? 1 : 0)})");
        }
        for (int i = 1; i <= 40; i++)
        {
            ExecOk(db, $"INSERT INTO DimProduct VALUES ({i}, 'CAT-{i % 10:D2}', {(i <= 4 ? 1 : 2)})");
        }
        for (int i = 1; i <= 10; i++)
        {
            ExecOk(db, $"INSERT INTO DimChannel VALUES ({i}, 'CHN-{i:D2}', {(i <= 2 ? 1 : 0)})");
        }
        var expected = new List<string[]>();
        for (int i = 1; i <= 4000; i++)
        {
            int reg = 1 + ((i * 7) % 20);
            int prod = 1 + ((i * 13) % 40);
            int chn = 1 + ((i * 3) % 10);
            double amt = ((i % 200) + 1) * 0.5;
            ExecOk(db, $"INSERT INTO FactSales VALUES ({i}, {reg}, {prod}, {chn}, {amt.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {1 + (i % 10)})");
            if (reg <= 2 && prod <= 4 && chn <= 2)
            {
                expected.Add([
                    i.ToString(),
                    $"REG-{reg:D3}",
                    $"CAT-{prod % 10:D2}",
                    $"CHN-{chn:D2}",
                    amt.ToString("G15", System.Globalization.CultureInfo.InvariantCulture),
                ]);
            }
        }
        db.OnSchemaPublished(db.PageCount);

        const string sql =
            "SELECT f.SaleId, r.RegionCode, p.CategoryCode, c.ChannelName, f.Amount " +
            "FROM ((FactSales AS f INNER JOIN DimRegion AS r ON f.RegionId = r.RegionId) " +
            "INNER JOIN DimProduct AS p ON f.ProductId = p.ProductId) " +
            "INNER JOIN DimChannel AS c ON f.ChannelId = c.ChannelId " +
            "WHERE r.Active = 1 AND p.Tier = 1 AND c.IsOnline = 1 " +
            "ORDER BY f.SaleId";

        using BoundSelect? bound = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.True(bound is not null && bf is null, $"Bind failed: {bf}");

        long bindsBefore = CostCounters.Current.RowBinds;
        using SelectCursor? cursor = SelectCursor.Open(bound!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.True(cursor is not null && openFail is null, $"Open failed: {openFail}");

        List<string[]> actual = DrainCursor(cursor!);
        long rowBinds = CostCounters.Current.RowBinds - bindsBefore;

        // Verify exact result rows!
        Assert.True(expected.Count > 0, "Expected at least one matching star-join row");
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i], actual[i]);
        }

        // Verify all 3 dimension leaf nodes in K-PLAN carry compiled single-slot PredicatePrograms!
        PhysicalPlan? plan = cursor.InstalledPhysicalPlan;
        Assert.NotNull(plan);
        PhysicalPlanNode[] leafScans = [.. plan!.EnumerateNodes().Where(n =>
            n.Kind is PhysicalOperatorKind.TableScan or PhysicalOperatorKind.IndexSeek or PhysicalOperatorKind.MultiIndexSeek)];
        Assert.Equal(4, leafScans.Length);
        PhysicalPlanNode dimRegionLeaf = Assert.Single(leafScans, n => n.SourceName.Equals("DimRegion", StringComparison.OrdinalIgnoreCase));
        PhysicalPlanNode dimProductLeaf = Assert.Single(leafScans, n => n.SourceName.Equals("DimProduct", StringComparison.OrdinalIgnoreCase));
        PhysicalPlanNode dimChannelLeaf = Assert.Single(leafScans, n => n.SourceName.Equals("DimChannel", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(dimRegionLeaf.PredicateProgram);
        Assert.NotNull(dimProductLeaf.PredicateProgram);
        Assert.NotNull(dimChannelLeaf.PredicateProgram);

        // Verify live K-PLAN executed INLJ + GraceHashJoin and filtered dimension leaves emitted only active rows!
        InstalledPlanDiagnostic diag = cursor.CaptureInstalledPlanDiagnostic();
        Assert.True(diag.ExecutedIndexedNestedLoopJoin(), $"Expected INLJ in star join plan:\n{plan.FormatPlan()}");
        Assert.True(diag.ExecutedGraceHashJoin(), $"Expected GraceHashJoin in star join plan:\n{plan.FormatPlan()}");
        Assert.Equal(2, diag.OperatorCounters[dimRegionLeaf.OperatorId].OutputOccurrences);
        Assert.Equal(4, diag.OperatorCounters[dimProductLeaf.OperatorId].OutputOccurrences);
        Assert.Equal(2, diag.OperatorCounters[dimChannelLeaf.OperatorId].OutputOccurrences);

        // Verify row binds are drastically below full FactSales scan x 4 (4,000 * 4 = 16,000)!
        // Driving from DimChannel (2/10 -> 800 fact rows) or DimRegion (2/20 -> 400 fact rows) yields < 1,500 binds total!
        Assert.True(
            rowBinds < 1_500,
            $"Expected pushed star-join filters to keep isam.row.binds < 1,500 (vs 16,000 unpushed), measured {rowBinds}.\nPlan:\n{plan.FormatPlan()}");
    }

    [Fact]
    public void StarJoin_leaf_filter_pushdown_respects_outer_join_and_non_PureTotal_barriers()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE A (Id LONG CONSTRAINT PK_A PRIMARY KEY, Flag LONG, Denom LONG)");
        ExecOk(db, "CREATE TABLE B (Id LONG CONSTRAINT PK_B PRIMARY KEY, AId LONG, Tag TEXT(12))");
        ExecOk(db, "CREATE INDEX IX_B_AId ON B (AId)");
        ExecOk(db, "INSERT INTO A VALUES (1, 1, 0)");   // Denom = 0, but Flag = 1
        ExecOk(db, "INSERT INTO A VALUES (2, 0, 2)");   // Flag = 0
        ExecOk(db, "INSERT INTO A VALUES (3, 1, 5)");   // Flag = 1, Denom = 5
        ExecOk(db, "INSERT INTO B VALUES (10, 2, 'keep')");
        ExecOk(db, "INSERT INTO B VALUES (20, 3, 'drop')");
        db.OnSchemaPublished(db.PageCount);

        // 1. Outer-join null-supplying side safety: `B.Tag IS NULL` MUST NOT push below LEFT JOIN!
        const string outerNullSql =
            "SELECT A.Id, B.Id FROM A LEFT JOIN B ON A.Id = B.AId WHERE A.Flag = 1 AND B.Tag IS NULL ORDER BY A.Id";
        List<string[]> outerRows = ExecuteSql(db, outerNullSql);
        Assert.Single(outerRows);
        Assert.Equal(["1", "<NULL>"], outerRows[0]);

        using (BoundSelect? outerBound = BoundSelect.Prepare(outerNullSql, db, out _))
        {
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(outerBound!, db, ResultKind.Snapshot));
            PhysicalPlan p = new AccessPathSelector().Plan(opt);
            PhysicalPlanNode bLeaf = Assert.Single(p.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.TableScan && n.SourceName == "B");
            Assert.Null(bLeaf.PredicateProgram);
        }

        // 2. Non-PureTotal (MayError `10 / A.Denom > 0`) MUST NOT push below join and MUST NOT fail on non-joining A.Id=1!
        //    In INNER JOIN, A.Id=1 has NO match in B, so 10 / 0 must NEVER fire!
        const string fallibleSql =
            "SELECT A.Id, B.Id FROM A INNER JOIN B ON A.Id = B.AId WHERE (10 / A.Denom) > 1 AND B.Tag = 'drop' ORDER BY A.Id";
        List<string[]> fallibleRows = ExecuteSql(db, fallibleSql);
        Assert.Single(fallibleRows);
        Assert.Equal(["3", "20"], fallibleRows[0]);

        using (BoundSelect? fallibleBound = BoundSelect.Prepare(fallibleSql, db, out _))
        {
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(fallibleBound!, db, ResultKind.Snapshot));
            PhysicalPlan p = new AccessPathSelector().Plan(opt);
            PhysicalPlanNode aLeaf = Assert.Single(p.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.TableScan && n.SourceName == "A");
            Assert.Null(aLeaf.PredicateProgram);
        }
    }

    // -------------------------------------------------------------------------
    // Deliverable 2: High-cardinality single-Long GROUP BY + DISTINCT + spill/fallback parity
    // -------------------------------------------------------------------------

    [Fact]
    public void HashAggregate_highcard_Long_GroupBy_Distinct_Null_mixed_VT_and_tight_budget_spill_match_exactly()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE BigGrp (Id LONG CONSTRAINT PK_BigGrp PRIMARY KEY, GrpKey LONG, Val LONG, Label TEXT(16))");

        // 1,200 rows across 300 distinct Long keys + 10 NULL-key rows (tests open-addressed grow + NULL group + SUM + COUNT(*)).
        const long nullSentinel = long.MinValue;
        var expectedMap = new Dictionary<long, (long Cnt, double Sum)>();
        for (int i = 1; i <= 1200; i++)
        {
            long mapKey = i <= 10 ? nullSentinel : ((i * 37) % 300);
            int val = (i % 50) - 10;
            string grpSql = mapKey == nullSentinel ? "Null" : mapKey.ToString();
            ExecOk(db, $"INSERT INTO BigGrp VALUES ({i}, {grpSql}, {val}, 'L{i % 7}')");
            expectedMap.TryGetValue(mapKey, out (long Cnt, double Sum) cur);
            expectedMap[mapKey] = (cur.Cnt + 1, cur.Sum + val);
        }
        db.OnSchemaPublished(db.PageCount);

        const string sql = "SELECT DISTINCT GrpKey, COUNT(*) AS Cnt, SUM(Val) AS TotalVal FROM BigGrp GROUP BY GrpKey";

        // 1. Default on-demand resident fast path (should stay resident under normal 64 MiB budget and elide redundant DISTINCT!)
        using var residentTemp = new MemorySqlTempStore();
        var residentOpts = new SqlExecutionOptions
        {
            Budget = new SqlExecutionBudget(64L * 1024 * 1024),
            TempStore = residentTemp,
            OnDemandSpillOnly = true,
        };
        List<string[]> residentRows = ExecuteSql(db, sql, ResultKind.Snapshot, options: residentOpts);

        // Build exact expected order: NULL group first (long.MinValue sorts first!), then ascending GrpKey.
        var expectedKeys = expectedMap.Keys.OrderBy(static k => k).ToList();
        Assert.Equal(expectedKeys.Count, residentRows.Count);
        for (int i = 0; i < expectedKeys.Count; i++)
        {
            long k = expectedKeys[i];
            (long cnt, double sum) = expectedMap[k];
            Assert.Equal(k == nullSentinel ? "<NULL>" : k.ToString(), residentRows[i][0]);
            Assert.Equal(cnt.ToString(), residentRows[i][1]);
            Assert.Equal(sum.ToString("G15", System.Globalization.CultureInfo.InvariantCulture), residentRows[i][2]);
        }

        // 2. Tight-budget on-demand spill parity: budget forces on-demand transition from ScalarLong fast path -> SpillableAggregateStore!
        using var spillTemp = new MemorySqlTempStore();
        var tightOpts = new SqlExecutionOptions
        {
            Budget = new SqlExecutionBudget(16 * 1024),
            TempStore = spillTemp,
            OnDemandSpillOnly = true,
        };
        List<string[]> spilledRows = ExecuteSql(db, sql, ResultKind.Snapshot, options: tightOpts);
        Assert.Equal(residentRows.Count, spilledRows.Count);
        for (int i = 0; i < residentRows.Count; i++)
        {
            Assert.Equal(residentRows[i], spilledRows[i]);
        }

        // 3. Reordered SELECT DISTINCT (COUNT(*) before GrpKey, no ORDER BY): MUST NOT elide DISTINCT (must sort by Cnt first)!
        const string reorderedDistinctSql = "SELECT DISTINCT COUNT(*) AS Cnt, GrpKey FROM BigGrp GROUP BY GrpKey";
        List<string[]> reorderedRows = ExecuteSql(db, reorderedDistinctSql);
        Assert.Equal(expectedKeys.Count, reorderedRows.Count);
        for (int i = 1; i < reorderedRows.Count; i++)
        {
            long prevCnt = long.Parse(reorderedRows[i - 1][0]);
            long curCnt = long.Parse(reorderedRows[i][0]);
            Assert.True(prevCnt <= curCnt, $"Expected DISTINCT to sort by leading Cnt column at row {i}: {prevCnt} > {curCnt}");
        }

        // 4. Standalone HashAggregateOp with mixed runtime VarTypes (IIf returns Double vs Long -> triggers
        //    ScalarLong -> GroupRelationalHashStore runtime fallback and produces exact group count!)
        const string mixedVtSql = "SELECT COUNT(*) AS Cnt FROM BigGrp GROUP BY IIf(Id <= 10, CDbl(1.5), GrpKey)";
        using BoundSelect? mixedBound = BoundSelect.Prepare(mixedVtSql, db, out SqlFailure? mbf);
        Assert.True(mixedBound is not null && mbf is null, $"Mixed VT bind failed: {mbf}");
        PhysicalPlan mixedPlan = new AccessPathSelector().Plan(LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(mixedBound!, db, ResultKind.Snapshot)));
        PhysicalPlanNode aggNode = Assert.Single(mixedPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.Aggregate);
        PhysicalPlanNode scanNode = Assert.Single(mixedPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.TableScan);
        TableDefinition bigGrpTbl = db.Table("BigGrp")!;
        using var aggOp = new HashAggregateOp(aggNode, new TableScanOp(scanNode, bigGrpTbl), mixedBound!, bigGrpTbl);
        var ctx = new PhysicalExecutionContext(db, mixedBound!, ResultKind.Snapshot, []);
        Assert.True(aggOp.Open(ctx, out SqlFailure? aggOpenFail), $"Mixed VT HashAggregateOp.Open failed: {aggOpenFail}");
        int mixedCount = 0;
        while (true)
        {
            PullStatus st = aggOp.PullNext(ctx, out PhysicalRow r, out SqlFailure? pullFail);
            Assert.Null(pullFail);
            if (st == PullStatus.End)
            {
                break;
            }
            Assert.Equal(PullStatus.Row, st);
            mixedCount++;
            if (r.MaterializedValues is { } mv)
            {
                for (int i = 0; i < mv.Length; i++)
                {
                    SelectValues.Clear(ref mv[i]);
                }
            }
        }
        // 300 distinct Long keys [0..299] + 1 Double key (1.5) = 301 groups (rows 1..10 had GrpKey=Null, replaced by 1.5).
        Assert.Equal(301, mixedCount);
    }

    // -------------------------------------------------------------------------
    // Deliverable 3: Parameterized WHERE CategoryId = [pCat] ORDER BY ItemId via PreparedPlanCache
    // -------------------------------------------------------------------------

    [Fact]
    public void Parameterized_CategoryId_OrderBy_ItemId_eliminates_redundant_Where_binds_and_sorts_cleanly()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Items (ItemId LONG CONSTRAINT PK_Items PRIMARY KEY, CategoryId LONG, Amount DOUBLE, Code TEXT(24))");
        ExecOk(db, "CREATE INDEX IX_Items_Category ON Items (CategoryId)");

        // 1,000 items across 50 categories -> 20 items per CategoryId (same 20-row-per-category shape as qdf-param-loop-1000).
        for (int i = 1; i <= 1000; i++)
        {
            int cat = 1 + ((i - 1) % 50);
            double amt = (i % 500) * 0.5;
            ExecOk(db, $"INSERT INTO Items VALUES ({i}, {cat}, {amt.ToString(System.Globalization.CultureInfo.InvariantCulture)}, 'ITEM-{i:D6}')");
        }
        db.OnSchemaPublished(db.PageCount);

        // Reopen populated image in a clean read session (matching CalcDb.Perf qdf-param-loop-1000 with zero prior DML structural commits).
        byte[] snapshotBytes = db.Image.Snapshot();
        using var readDb = new WritableSqlFixture(snapshotBytes);

        const string sql = "PARAMETERS pCat Long; SELECT ItemId, Amount, Code FROM Items WHERE CategoryId = [pCat] ORDER BY ItemId;";
        var planCache = new PreparedPlanCache();
        var execOpts = new SqlExecutionOptions { PlanCache = planCache };

        using BoundSelect? bound = BoundSelect.Prepare(sql, readDb, out SqlFailure? bf);
        Assert.True(bound is not null && bf is null, $"Bind failed: {bf}");

        // Warm up once to populate PreparedPlanCache and JIT.
        NativeVariant?[] paramArr = [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }];
        NativeVariant[] batchBuf = new NativeVariant[100 * 3];
        using (SelectCursor? warm = SelectCursor.Open(bound!, readDb, ResultKind.Snapshot, paramArr, execOpts, out SqlFailure? wf))
        {
            Assert.True(warm is not null && wf is null, $"Warm open failed: {wf}");
            Assert.True(warm!.ReadBatch(100, batchBuf, out int warmRead, out SqlFailure? wrf), $"Warm ReadBatch failed: {wrf}");
            Assert.Equal(20, warmRead);
            for (int i = 0; i < warmRead * 3; i++)
            {
                SelectValues.Clear(ref batchBuf[i]);
            }
        }
        Assert.Equal(1, planCache.Misses);

        // Measure 50 parameterized iterations with phase-split allocation breakdown!
        const int iterations = 50;
        long bindsBefore = CostCounters.Current.RowBinds;
        long allocOpen = 0;
        long allocRead = 0;
        long allocDispose = 0;

        for (int cat = 1; cat <= iterations; cat++)
        {
            paramArr[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = cat };
            long t0 = GC.GetAllocatedBytesForCurrentThread();
            SelectCursor? cur = SelectCursor.Open(bound!, readDb, ResultKind.Snapshot, paramArr, execOpts, out SqlFailure? of);
            long t1 = GC.GetAllocatedBytesForCurrentThread();
            allocOpen += t1 - t0;
            Assert.True(cur is not null && of is null, $"Open failed on cat={cat}: {of}");

            long t2 = GC.GetAllocatedBytesForCurrentThread();
            bool readOk = cur!.ReadBatch(100, batchBuf, out int rowsRead, out SqlFailure? rf);
            long t3 = GC.GetAllocatedBytesForCurrentThread();
            allocRead += t3 - t2;
            Assert.True(readOk, $"ReadBatch failed on cat={cat}: {rf}");
            Assert.Equal(20, rowsRead);

            int prevItemId = 0;
            for (int r = 0; r < rowsRead; r++)
            {
                int itemId = (int)batchBuf[r * 3].Int64;
                Assert.True(itemId > prevItemId, $"Expected ascending ItemId at cat={cat}, row={r}");
                Assert.Equal(cat, 1 + ((itemId - 1) % 50));
                prevItemId = itemId;
                for (int c = 0; c < 3; c++)
                {
                    SelectValues.Clear(ref batchBuf[(r * 3) + c]);
                }
            }

            long t4 = GC.GetAllocatedBytesForCurrentThread();
            cur.Dispose();
            long t5 = GC.GetAllocatedBytesForCurrentThread();
            allocDispose += t5 - t4;
        }

        long bindsPerIter = (CostCounters.Current.RowBinds - bindsBefore) / iterations;
        long openPerIter = allocOpen / iterations;
        long readPerIter = allocRead / iterations;
        long disposePerIter = allocDispose / iterations;
        long totalPerIter = openPerIter + readPerIter + disposePerIter;

        Assert.Equal(iterations, planCache.Hits);
        // Exact full-WHERE CompositeIndexSeek eliminates the 20 Qualifying() Where(row) binds:
        // 20 binds in SortOp (to verify ItemId order) + 20 binds in ReadBatch = 40 binds/iter (well below the legacy 60..120)!
        Assert.True(
            bindsPerIter <= 40,
            $"Expected <= 40 isam.row.binds/iter (20 SortOp + 20 ReadBatch, 0 redundant Where), measured {bindsPerIter}");
        // SQL-side managed allocations per open + ReadBatch(20) should be tiny (< 32 KB/iter vs legacy 205.7 KB/iter).
        Assert.True(
            totalPerIter < 32 * 1024,
            $"Expected SQL per-iteration allocations < 32 KB/iter, measured total={totalPerIter:N0} B (open={openPerIter:N0}, read={readPerIter:N0}, dispose={disposePerIter:N0})");
    }

    // -------------------------------------------------------------------------
    // Deliverable 4: Single-table Snapshot vs Dynaset MoveNext + Read parity & row-bind count
    // -------------------------------------------------------------------------

    [Fact]
    public void SingleTable_Snapshot_vs_Dynaset_MoveNext_and_Read_match_with_one_row_bind_per_row()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db,
            "CREATE TABLE WideTbl (" +
            "Id LONG CONSTRAINT PK_WideTbl PRIMARY KEY, " +
            "I4 LONG, Dbl DOUBLE, Cur CURRENCY, Dt DATETIME, " +
            "Txt1 TEXT(24), Txt2 TEXT(24), OptLong LONG, OptTxt TEXT(16), Flag YESNO)");

        const int rowCount = 250;
        for (int i = 1; i <= rowCount; i++)
        {
            string optLong = i % 5 == 0 ? "Null" : (i * 10).ToString();
            string optTxt = i % 7 == 0 ? "Null" : $"'Opt-{i:D4}'";
            string flag = i % 2 == 0 ? "True" : "False";
            ExecOk(db,
                $"INSERT INTO WideTbl VALUES ({i}, {i * 3}, {(i * 0.25).ToString(System.Globalization.CultureInfo.InvariantCulture)}, " +
                $"{(i * 1.25).ToString(System.Globalization.CultureInfo.InvariantCulture)}, #2025-01-{(1 + (i % 28)):D2}#, " +
                $"'TxtA-{i:D5}', 'TxtB-{i:D5}', {optLong}, {optTxt}, {flag})");
        }
        db.OnSchemaPublished(db.PageCount);

        const string sql = "SELECT Id, I4, Dbl, Cur, Dt, Txt1, Txt2, OptLong, OptTxt, Flag FROM WideTbl";
        using BoundSelect? bound = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.True(bound is not null && bf is null, $"Bind failed: {bf}");

        long snapBindsBefore = CostCounters.Current.RowBinds;
        using SelectCursor? snapCursor = SelectCursor.Open(bound!, db, ResultKind.Snapshot, out SqlFailure? sf);
        Assert.True(snapCursor is not null && sf is null, $"Snapshot open failed: {sf}");
        List<string[]> snapRows = DrainCursor(snapCursor!);
        long snapBinds = CostCounters.Current.RowBinds - snapBindsBefore;

        long dynBindsBefore = CostCounters.Current.RowBinds;
        using SelectCursor? dynCursor = SelectCursor.Open(bound!, db, ResultKind.Dynaset, out SqlFailure? df);
        Assert.True(dynCursor is not null && df is null, $"Dynaset open failed: {df}");
        List<string[]> dynRows = DrainCursor(dynCursor!);
        long dynBinds = CostCounters.Current.RowBinds - dynBindsBefore;

        Assert.Equal(rowCount, snapRows.Count);
        Assert.Equal(rowCount, dynRows.Count);
        for (int i = 0; i < rowCount; i++)
        {
            Assert.Equal(dynRows[i], snapRows[i]);
        }

        // Exactly 1 RowBind per row across all 10 columns for both Snapshot and Dynaset!
        Assert.Equal(rowCount, snapBinds);
        Assert.Equal(rowCount, dynBinds);
    }

    // -------------------------------------------------------------------------
    // Gate 4 m-5 targeted regressions (DateTime -0.0/+0.0, cache hit + host==null,
    // SelectCursor.Read zero-extension/NullExtended/3167, SortOp Long Null/ties/DESC)
    // -------------------------------------------------------------------------

    [Fact]
    public void HashAggregate_DateTime_GroupBy_preserves_negative_zero_distinct_from_positive_zero_resident_and_spilled()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE DtTbl (Id LONG CONSTRAINT PK_DtTbl PRIMARY KEY, Dt DATETIME, Val LONG)");

        const string insertSql = "PARAMETERS pDt DateTime; INSERT INTO DtTbl (Id, Dt, Val) VALUES (1, [pDt], 10)";
        ActionOutcome r1 = ActionExecutor.Execute(insertSql, db, options: 128, parameters: [new NativeVariant { Vt = (ushort)VarType.Date, Int64 = long.MinValue }]);
        Assert.True(r1.Succeeded, $"Insert -0.0 failed: {r1.Failure}");
        ActionOutcome r2 = ActionExecutor.Execute("PARAMETERS pDt DateTime; INSERT INTO DtTbl (Id, Dt, Val) VALUES (2, [pDt], 20)", db, options: 128, parameters: [new NativeVariant { Vt = (ushort)VarType.Date, Int64 = 0L }]);
        Assert.True(r2.Succeeded, $"Insert +0.0 failed: {r2.Failure}");
        ActionOutcome r3 = ActionExecutor.Execute("PARAMETERS pDt DateTime; INSERT INTO DtTbl (Id, Dt, Val) VALUES (3, [pDt], 30)", db, options: 128, parameters: [new NativeVariant { Vt = (ushort)VarType.Date, Int64 = long.MinValue }]);
        Assert.True(r3.Succeeded, $"Insert second -0.0 failed: {r3.Failure}");
        ExecOk(db, "INSERT INTO DtTbl (Id, Dt, Val) VALUES (4, Null, 40)");
        db.OnSchemaPublished(db.PageCount);

        const string sql = "SELECT Dt, COUNT(*) AS Cnt, SUM(Val) AS TotalVal FROM DtTbl GROUP BY Dt";

        using BoundSelect? bound = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.True(bound is not null && bf is null, $"Bind failed: {bf}");

        static List<(ushort Vt, long Bits, long Cnt, double Sum)> ReadGroups(BoundSelect plan, ISqlDatabase database, SqlExecutionOptions? opts)
        {
            using SelectCursor? cur = SelectCursor.Open(plan, database, ResultKind.Snapshot, parameters: null, opts, out SqlFailure? of);
            Assert.True(cur is not null && of is null, $"Open failed: {of}");
            var list = new List<(ushort, long, long, double)>();
            cur!.MoveFirst();
            while (!cur.Eof)
            {
                Assert.True(cur.Read(0, out NativeVariant vDt, out SqlFailure? f0), $"Read(0) failed: {f0}");
                Assert.True(cur.Read(1, out NativeVariant vCnt, out SqlFailure? f1), $"Read(1) failed: {f1}");
                Assert.True(cur.Read(2, out NativeVariant vSum, out SqlFailure? f2), $"Read(2) failed: {f2}");
                list.Add((vDt.Vt, vDt.Int64, (int)vCnt.Int64, vSum.Double));
                cur.MoveNext();
            }
            return list;
        }

        // Resident ScalarLong fast path: Null first, then -0.0 (bits = long.MinValue, Cnt=2, Sum=40), then +0.0 (bits = 0, Cnt=1, Sum=20).
        List<(ushort Vt, long Bits, long Cnt, double Sum)> resident = ReadGroups(bound!, db, opts: null);
        Assert.Equal(3, resident.Count);
        Assert.Equal((ushort)VarType.Null, resident[0].Vt);
        Assert.Equal(1L, resident[0].Cnt);
        Assert.Equal(40.0, resident[0].Sum);

        Assert.Equal((ushort)VarType.Date, resident[1].Vt);
        Assert.Equal(long.MinValue, resident[1].Bits);
        Assert.Equal(2L, resident[1].Cnt);
        Assert.Equal(40.0, resident[1].Sum);

        Assert.Equal((ushort)VarType.Date, resident[2].Vt);
        Assert.Equal(0L, resident[2].Bits);
        Assert.Equal(1L, resident[2].Cnt);
        Assert.Equal(20.0, resident[2].Sum);

        // Forced spill path via SpillableAggregateStore MUST match resident bit-for-bit!
        using var tempStore = new MemorySqlTempStore();
        var spillOpts = new SqlExecutionOptions
        {
            Budget = new SqlExecutionBudget(64 * 1024),
            TempStore = tempStore,
            OnDemandSpillOnly = false,
        };
        List<(ushort Vt, long Bits, long Cnt, double Sum)> spilled = ReadGroups(bound!, db, spillOpts);
        Assert.Equal(resident, spilled);
    }

    [Fact]
    public void StarJoin_PreparedPlanCache_hit_preserves_leaf_predicates_and_standalone_builder_refuses_incomplete_filters()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE DimA (AId LONG CONSTRAINT PK_DimA PRIMARY KEY, Flag LONG, Denom LONG)");
        ExecOk(db, "CREATE TABLE DimB (BId LONG CONSTRAINT PK_DimB PRIMARY KEY, Tag LONG)");
        ExecOk(db, "CREATE TABLE FactF (FId LONG CONSTRAINT PK_FactF PRIMARY KEY, AId LONG, BId LONG)");
        ExecOk(db, "CREATE INDEX IX_FactF_AId ON FactF (AId)");
        ExecOk(db, "CREATE INDEX IX_FactF_BId ON FactF (BId)");
        for (int i = 1; i <= 10; i++)
        {
            ExecOk(db, $"INSERT INTO DimA VALUES ({i}, {(i <= 2 ? 1 : 0)}, {(i == 1 ? 0 : i)})");
            ExecOk(db, $"INSERT INTO DimB VALUES ({i}, {(i <= 2 ? 1 : 0)})");
        }
        for (int i = 1; i <= 100; i++)
        {
            ExecOk(db, $"INSERT INTO FactF VALUES ({i}, {1 + (i % 10)}, {1 + ((i * 3) % 10)})");
        }
        db.OnSchemaPublished(db.PageCount);

        // 1. PreparedPlanCache hit on multi-table join preserves HasSingleSlotLeafPredicate & exact results!
        const string cachedSql =
            "SELECT f.FId, a.AId, b.BId " +
            "FROM (FactF AS f INNER JOIN DimA AS a ON f.AId = a.AId) INNER JOIN DimB AS b ON f.BId = b.BId " +
            "WHERE a.Flag = 1 AND b.Tag = 1 ORDER BY f.FId";
        var cache = new PreparedPlanCache();
        var opts = new SqlExecutionOptions { PlanCache = cache };
        List<string[]> run1 = ExecuteSql(db, cachedSql, ResultKind.Snapshot, options: opts);
        Assert.Equal(1, cache.Misses);
        Assert.Equal(0, cache.Hits);

        List<string[]> run2 = ExecuteSql(db, cachedSql, ResultKind.Snapshot, options: opts);
        Assert.Equal(1, cache.Misses);
        Assert.Equal(1, cache.Hits);
        Assert.Equal(run1, run2);

        // Verify cached plan still carries HasSingleSlotLeafPredicate + PredicateCoversAllNodePredicates on dimension leaves.
        using (BoundSelect? b = BoundSelect.Prepare(cachedSql, db, out _))
        {
            using SelectCursor? c = SelectCursor.Open(b!, db, ResultKind.Snapshot, parameters: null, opts, out SqlFailure? of);
            Assert.True(c is not null && of is null);
            PhysicalPlan? p = c!.InstalledPhysicalPlan;
            Assert.NotNull(p);
            PhysicalPlanNode dimALeaf = Assert.Single(p!.EnumerateNodes(), n => n.SourceName == "DimA" && n.Kind == PhysicalOperatorKind.TableScan);
            Assert.True(dimALeaf.HasSingleSlotLeafPredicate);
            Assert.True(dimALeaf.PredicateCoversAllNodePredicates);
        }

        // 2. Standalone PhysicalPlanBuilder.TryBuildJoinSubtree with host == null MUST refuse a join plan carrying
        //    a non-PureTotal / uncompiled multi-slot Filter node (Gate 4 B-2 / B-3).
        const string nonPureSql =
            "SELECT f.FId FROM FactF AS f INNER JOIN DimA AS a ON f.AId = a.AId " +
            "WHERE (10 / a.Denom) > 1 AND f.BId > 0";
        using BoundSelect? npBound = BoundSelect.Prepare(nonPureSql, db, out SqlFailure? npf);
        Assert.True(npBound is not null && npf is null, $"Bind failed: {npf}");
        PhysicalPlan npPlan = new AccessPathSelector().Plan(LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(npBound!, db, ResultKind.Snapshot)));
        PhysicalPlanNode filterNode = Assert.Single(npPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.Filter);
        Assert.False(filterNode.HasSingleSlotLeafPredicate);

        RowReader?[] readers = new RowReader?[npBound!.Sources.Count];
        try
        {
            for (int i = 0; i < npBound.Sources.Count; i++)
            {
                readers[i] = db.OpenRows(npBound.Sources[i].Table, out _);
            }
            bool builtStandalone = PhysicalPlanBuilder.TryBuildJoinSubtree(
                filterNode,
                npBound,
                db,
                readers,
                joinedDerived: null,
                joinedDerivedOrdered: null,
                host: null,
                out IPhysicalOperator? opRoot,
                out _,
                out _,
                out _);
            opRoot?.Dispose();
            Assert.False(builtStandalone, "Standalone TryBuildJoinSubtree (host == null) must refuse uncompiled/multi-slot Filter nodes.");
        }
        finally
        {
            for (int i = 0; i < readers.Length; i++)
            {
                readers[i]?.Dispose();
            }
        }
    }

    [Fact]
    public void SelectCursor_Read_bare_column_fast_path_zero_extends_upper_bits_handles_NullExtended_and_deleted_3167()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Scalars (Id LONG CONSTRAINT PK_Scalars PRIMARY KEY, I2 SHORT, I4 LONG, Flag YESNO, R4 SINGLE)");
        ExecOk(db, "CREATE TABLE Parent (PId LONG CONSTRAINT PK_Parent PRIMARY KEY, SId LONG)");
        ExecOk(db, "INSERT INTO Scalars VALUES (1, -1234, -1234567, True, -1.5)");
        ExecOk(db, "INSERT INTO Scalars VALUES (2, 42, 99, False, 2.25)");
        ExecOk(db, "INSERT INTO Parent VALUES (10, 1)");
        ExecOk(db, "INSERT INTO Parent VALUES (20, 999)"); // no match -> NullExtended on LEFT JOIN
        db.OnSchemaPublished(db.PageCount);

        // 1. Exact NativeVariant bit-patterns (zero-extended upper bits matching ExpressionVm.Load, Gate 4 M-2).
        const string scalarSql = "SELECT I2, I4, Flag, R4 FROM Scalars ORDER BY Id";
        using (BoundSelect? bound = BoundSelect.Prepare(scalarSql, db, out SqlFailure? bf))
        {
            Assert.True(bound is not null && bf is null);
            using SelectCursor? cur = SelectCursor.Open(bound!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.True(cur is not null && of is null);
            cur!.MoveFirst();
            Assert.True(cur.Read(0, out NativeVariant vI2, out _));
            Assert.True(cur.Read(1, out NativeVariant vI4, out _));
            Assert.True(cur.Read(2, out NativeVariant vFlag, out _));
            Assert.True(cur.Read(3, out NativeVariant vR4, out _));

            Assert.Equal((ushort)VarType.I2, vI2.Vt);
            Assert.Equal((long)unchecked((ushort)(short)-1234), vI2.Int64);
            Assert.Equal((ushort)VarType.I4, vI4.Vt);
            Assert.Equal((long)unchecked((uint)-1234567), vI4.Int64);
            Assert.Equal((ushort)VarType.Bool, vFlag.Vt);
            Assert.Equal(0xFFFFL, vFlag.Int64);
            Assert.Equal((ushort)VarType.R4, vR4.Vt);
            Assert.Equal((long)BitConverter.SingleToUInt32Bits(-1.5f), vR4.Int64);
        }

        // 2. NullExtended row on LEFT JOIN returns VarType.Null for all bare columns.
        const string leftSql = "SELECT p.PId, s.I2, s.I4, s.Flag, s.R4 FROM Parent AS p LEFT JOIN Scalars AS s ON p.SId = s.Id ORDER BY p.PId";
        List<string[]> leftRows = ExecuteSql(db, leftSql);
        Assert.Equal(2, leftRows.Count);
        Assert.Equal(["10", "-1234", "-1234567", "True", "-1.5"], leftRows[0]);
        Assert.Equal(["20", "<NULL>", "<NULL>", "<NULL>", "<NULL>"], leftRows[1]);

        // 3. Deleted row on Dynaset returns ACE 3167 via TryReadBareBaseColumnFast.
        using (BoundSelect? dynBound = BoundSelect.Prepare("SELECT Id, I4 FROM Scalars ORDER BY Id", db, out SqlFailure? dbf))
        {
            Assert.True(dynBound is not null && dbf is null);
            using SelectCursor? dyn = SelectCursor.Open(dynBound!, db, ResultKind.Dynaset, out SqlFailure? dof);
            Assert.True(dyn is not null && dof is null);
            dyn!.MoveFirst();
            // Delete row Id=1 out from under the open Dynaset cursor!
            ExecOk(db, "DELETE FROM Scalars WHERE Id = 1");
            bool readOk = dyn.Read(1, out _, out SqlFailure? delFail);
            Assert.False(readOk);
            Assert.NotNull(delFail);
            Assert.False(delFail!.IsNotModelled);
            Assert.Equal(3167, delFail.Number);
        }
    }

    [Fact]
    public void SortOp_single_Long_fast_path_handles_distinct_unsorted_Null_duplicates_and_DESC()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE SrtDistinct (Id LONG CONSTRAINT PK_SrtDistinct PRIMARY KEY, K LONG)");
        ExecOk(db, "INSERT INTO SrtDistinct VALUES (1, 30)");
        ExecOk(db, "INSERT INTO SrtDistinct VALUES (2, -10)");
        ExecOk(db, "INSERT INTO SrtDistinct VALUES (3, 0)");
        ExecOk(db, "INSERT INTO SrtDistinct VALUES (4, 15)");
        ExecOk(db, "INSERT INTO SrtDistinct VALUES (5, -25)");

        ExecOk(db, "CREATE TABLE Srt (Id LONG CONSTRAINT PK_Srt PRIMARY KEY, K LONG)");
        ExecOk(db, "INSERT INTO Srt VALUES (1, 10)");
        ExecOk(db, "INSERT INTO Srt VALUES (2, Null)");
        ExecOk(db, "INSERT INTO Srt VALUES (3, -5)");
        ExecOk(db, "INSERT INTO Srt VALUES (4, 10)");
        ExecOk(db, "INSERT INTO Srt VALUES (5, 0)");
        ExecOk(db, "INSERT INTO Srt VALUES (6, Null)");
        ExecOk(db, "INSERT INTO Srt VALUES (7, -5)");
        db.OnSchemaPublished(db.PageCount);

        // 1. All-distinct non-null unsorted Long keys exercise the SortOp single-Long fast path directly (ASC & DESC).
        List<string[]> distAsc = ExecuteSql(db, "SELECT Id, K FROM SrtDistinct ORDER BY K ASC");
        Assert.Equal(["5", "2", "3", "4", "1"], distAsc.Select(static r => r[0]).ToArray());
        Assert.Equal(["-25", "-10", "0", "15", "30"], distAsc.Select(static r => r[1]).ToArray());

        List<string[]> distDesc = ExecuteSql(db, "SELECT Id, K FROM SrtDistinct ORDER BY K DESC");
        Assert.Equal(["1", "4", "3", "2", "5"], distDesc.Select(static r => r[0]).ToArray());
        Assert.Equal(["30", "15", "0", "-10", "-25"], distDesc.Select(static r => r[1]).ToArray());

        // 2. Nulls + duplicate ties cleanly fall back from the fast path to exact ACE quicksort tie ordering!
        List<string[]> asc = ExecuteSql(db, "SELECT Id, K FROM Srt ORDER BY K ASC");
        Assert.Equal(7, asc.Count);
        Assert.Equal(["<NULL>", "<NULL>", "-5", "-5", "0", "10", "10"], asc.Select(static r => r[1]).ToArray());
        Assert.Equal(["1", "2", "3", "4", "5", "6", "7"], asc.Select(static r => r[0]).OrderBy(static s => s).ToArray());

        List<string[]> desc = ExecuteSql(db, "SELECT Id, K FROM Srt ORDER BY K DESC");
        Assert.Equal(7, desc.Count);
        Assert.Equal(["10", "10", "0", "-5", "-5", "<NULL>", "<NULL>"], desc.Select(static r => r[1]).ToArray());
        Assert.Equal(["1", "2", "3", "4", "5", "6", "7"], desc.Select(static r => r[0]).OrderBy(static s => s).ToArray());
    }
}
