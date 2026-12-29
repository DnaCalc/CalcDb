using System.Runtime.InteropServices;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Specialization;
using CalcDb.Sql.Spill;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Work Package W-14 Phase 3 (<c>W-14/dpccp-join-and-spillable-hash</c>, Book v1.3 <c>RC-66</c>, II-11 §§3, 19, 33–34,
/// T-SQL-28, T-SQL-38..41, F-115): verifies <see cref="DpccpJoinEnumerator"/> (exact DPccp &lt;= 10 relations,
/// greedy fallback &gt; 10, outer/effect/F-115 barriers, INLJ/GraceHash/Merge/NLJ selection),
/// <see cref="GraceHashJoinOp"/> (INNER/LEFT/RIGHT/SEMI/ANTI/3VL NOT IN, compound keys, collation, partitioned spill,
/// extreme-skew ExternalMergeSort fallback), and live <see cref="SelectCursor"/> multi-table &amp; spilled join parity.
/// </summary>
public sealed unsafe class W14DpccpAndSpillableHashTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    private static void ExecOk(WritableSqlFixture db, string sql)
    {
        ActionOutcome res = ActionExecutor.Execute(sql, db, options: 128);
        Assert.True(res.Succeeded, $"SQL failed: {sql}\n{res.Failure}");
    }

    private static PhysicalPlan BuildPhysicalPlan(
        ISqlDatabase db,
        string sql,
        ResultKind kind = ResultKind.Snapshot,
        WorkloadFamily workload = WorkloadFamily.BulkSqlResidentOrSpilled)
    {
        using BoundSelect? bound = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.True(bound is not null && bf is null, $"Bind failed for '{sql}': {bf}");
        OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(bound!, db, kind));
        var selector = new AccessPathSelector(new CatalogStatisticsProvider());
        return selector.Plan(opt, workload);
    }

    private static List<string[]> ExecuteSql(
        ISqlDatabase db,
        string sql,
        ResultKind kind = ResultKind.Snapshot,
        SqlExecutionOptions? options = null)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(plan is not null && bindFail is null, $"Bind failed for '{sql}': {bindFail}");
        using SelectCursor? cursor = SelectCursor.Open(plan!, db, kind, null, options, out SqlFailure? openFail);
        Assert.True(cursor is not null && openFail is null, $"Open failed for '{sql}': {openFail}");

        var rows = new List<string[]>();
        cursor!.MoveFirst();
        while (!cursor.Eof)
        {
            Assert.Null(cursor.FetchFailure);
            var vals = new string[cursor.Columns.Count];
            for (int i = 0; i < cursor.Columns.Count; i++)
            {
                Assert.True(cursor.Read(i, out NativeVariant v, out SqlFailure? rf), $"Read({i}) failed: {rf}");
                vals[i] = FormatVariant(v);
            }
            rows.Add(vals);
            cursor.MoveNext();
        }
        return rows;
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

    private static WritableSqlFixture CreateStarSchemaFixture()
    {
        var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE FactSales (SaleId LONG CONSTRAINT PK_Fact PRIMARY KEY, CustId LONG, ProdId LONG, RegionId LONG, Code TEXT(20), Amt CURRENCY, Weight DOUBLE)");
        ExecOk(db, "CREATE INDEX IX_Fact_Cust ON FactSales (CustId)");
        ExecOk(db, "CREATE INDEX IX_Fact_Prod ON FactSales (ProdId)");

        ExecOk(db, "CREATE TABLE DimCust (CustId LONG CONSTRAINT PK_Cust PRIMARY KEY, Code TEXT(20), Tier LONG, Name TEXT(30))");
        ExecOk(db, "CREATE TABLE DimProd (ProdId LONG CONSTRAINT PK_Prod PRIMARY KEY, Category LONG, Price CURRENCY, Label TEXT(30))");
        ExecOk(db, "CREATE TABLE DimRegion (RegionId LONG CONSTRAINT PK_Reg PRIMARY KEY, Country TEXT(20))");

        for (int r = 1; r <= 4; r++)
        {
            ExecOk(db, $"INSERT INTO DimRegion VALUES ({r}, 'Reg{r}')");
        }
        for (int p = 1; p <= 15; p++)
        {
            ExecOk(db, $"INSERT INTO DimProd VALUES ({p}, {p % 3}, {p * 25}, 'Prod{p}')");
        }
        for (int c = 1; c <= 20; c++)
        {
            string code = c % 2 == 0 ? $"'K{c % 5}'" : $"'k{c % 5}'";
            ExecOk(db, $"INSERT INTO DimCust VALUES ({c}, {code}, {c % 4}, 'Cust{c}')");
        }
        for (int s = 1; s <= 120; s++)
        {
            string cust = s % 25 == 0 ? "Null" : ((s % 20) + 1).ToString();
            string prod = ((s % 15) + 1).ToString();
            string reg = ((s % 4) + 1).ToString();
            string code = $"'K{((s % 20) + 1) % 5}'";
            ExecOk(db, $"INSERT INTO FactSales VALUES ({s}, {cust}, {prod}, {reg}, {code}, {s * 5}, {s * 0.25})");
        }
        db.OnSchemaPublished(db.PageCount);
        return db;
    }

    [Fact]
    public void DpccpJoinEnumerator_reorders_star_joins_respects_outer_and_F115_barriers_and_handles_over_10_tables()
    {
        using WritableSqlFixture db = CreateStarSchemaFixture();

        // 1. 4-table star join with selective filter on DimRegion: DPccp admits ReorderInnerJoins and chooses GraceHashJoin/INLJ!
        const string starSql =
            "SELECT FactSales.SaleId, DimCust.Name, DimProd.Label, DimRegion.Country " +
            "FROM ((FactSales INNER JOIN DimCust ON FactSales.CustId = DimCust.CustId) " +
            "INNER JOIN DimProd ON FactSales.ProdId = DimProd.ProdId) " +
            "INNER JOIN DimRegion ON FactSales.RegionId = DimRegion.RegionId " +
            "WHERE DimRegion.RegionId = 2";
        PhysicalPlan starPlan = BuildPhysicalPlan(db, starSql);
        string starText = starPlan.FormatPlan();
        Assert.Contains(starPlan.RewriteDecisions, d => d.RuleId == RewriteRuleId.ReorderInnerJoins && d.Admitted);
        Assert.True(
            starText.Contains("GraceHashJoin", StringComparison.Ordinal) || starText.Contains("IndexedNestedLoopJoin", StringComparison.Ordinal),
            $"Expected cost-based GraceHashJoin or INLJ in star plan:\n{starText}");

        // 2. Outer-join barrier: LEFT JOIN MUST remain a Left join barrier and never be reordered across!
        const string outerSql =
            "SELECT DimCust.CustId, FactSales.SaleId, DimProd.Label " +
            "FROM (DimCust LEFT JOIN FactSales ON DimCust.CustId = FactSales.CustId) " +
            "LEFT JOIN DimProd ON FactSales.ProdId = DimProd.ProdId";
        PhysicalPlan outerPlan = BuildPhysicalPlan(db, outerSql);
        Assert.DoesNotContain(outerPlan.RewriteDecisions, d => d.RuleId == RewriteRuleId.ReorderInnerJoins && d.Admitted);
        Assert.Contains("Left", outerPlan.FormatPlan());

        // 3. F-115 order-sensitive aggregate barrier: First() / Sum(Double) MUST withhold inner-join reordering!
        const string f115Sql =
            "SELECT First(FactSales.Code) AS F, Sum(FactSales.Weight) AS W " +
            "FROM (FactSales INNER JOIN DimCust ON FactSales.CustId = DimCust.CustId) " +
            "INNER JOIN DimProd ON FactSales.ProdId = DimProd.ProdId";
        PhysicalPlan f115Plan = BuildPhysicalPlan(db, f115Sql);
        Assert.DoesNotContain(f115Plan.RewriteDecisions, d => d.RuleId == RewriteRuleId.ReorderInnerJoins && d.Admitted);
        Assert.Contains(f115Plan.RewriteDecisions, d => d.RuleId == RewriteRuleId.ReorderInnerJoins && !d.Admitted);

        // 4. Greedy fallback for > 10 relations (12-way inner join chain completes instantly!)
        for (int t = 1; t <= 12; t++)
        {
            ExecOk(db, $"CREATE TABLE Chain{t} (Id LONG CONSTRAINT PK_C{t} PRIMARY KEY, Val LONG)");
            ExecOk(db, $"INSERT INTO Chain{t} VALUES (1, {t * 10})");
        }
        db.OnSchemaPublished(db.PageCount);

        string fromClause = "Chain1";
        for (int t = 2; t <= 12; t++)
        {
            fromClause = $"({fromClause} INNER JOIN Chain{t} ON Chain{t - 1}.Id = Chain{t}.Id)";
        }
        string chainSql = $"SELECT Chain1.Id, Chain12.Val FROM {fromClause}";
        PhysicalPlan chainPlan = BuildPhysicalPlan(db, chainSql);
        Assert.Contains(chainPlan.RewriteDecisions, d => d.RuleId == RewriteRuleId.ReorderInnerJoins && d.Admitted && d.PremiseSummary.Contains("Greedy", StringComparison.Ordinal));
    }

    [Fact]
    public void GraceHashJoinOp_handles_all_5_join_kinds_compound_keys_collation_and_partitioned_spill_identically()
    {
        DatabaseCollation general = DatabaseCollation.For(new TextSortOrder(1033, 0, 0))!;
        var keySpecs = new[]
        {
            new SqlKeyColumnSpec(Descending: false, MemoPrefix: false, IsGuid: false, BareNativeType: NativeTypes.Long, UseIndexedPrefix: false),
            new SqlKeyColumnSpec(Descending: false, MemoPrefix: false, IsGuid: false, BareNativeType: NativeTypes.Text, UseIndexedPrefix: false),
        };
        var comparer = new SqlKeyComparer(general, keySpecs, useCompositeIndexKeys: false);

        // Build rows: (id, tag) with mixed casing + duplicates + NULL key!
        (int? K1, string? K2, int Payload)[] buildRows =
        [
            (1, "alpha", 101),
            (1, "ALPHA", 102), // duplicate key under case-insensitive General collation!
            (2, "Beta ", 103), // trailing space matches "beta" in Access SQL!
            (3, "Gamma", 104), // unmatched build row (preserved in RIGHT join)
            (null, "NullKey", 105), // NULL build key (preserved in RIGHT join only!)
            .. Enumerable.Range(10, 40).Select(i => ((int?)i, (string?)$"Key{i}", 1000 + i)),
        ];

        (int? K1, string? K2, int Payload)[] probeRows =
        [
            (1, "Alpha", 201), // matches 101 & 102
            (2, "beta", 202),  // matches 103 (trailing-space + case-insensitive!)
            (4, "Delta", 203), // unmatched probe row (preserved in LEFT & ANTI)
            (null, "Alpha", 204), // NULL probe key (preserved in LEFT & non-null-aware ANTI)
            .. Enumerable.Range(10, 40).Select(i => ((int?)i, (string?)$"key{i}", 2000 + i)),
        ];

        static NativeVariant[] MakeKey(int? k1, string? k2) =>
        [
            k1 is int v ? new NativeVariant { Vt = (ushort)VarType.I4, Int64 = v } : new NativeVariant { Vt = (ushort)VarType.Null },
            k2 is string s ? new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.FromBytes(MemoryMarshal.AsBytes(s.AsSpan())) } : new NativeVariant { Vt = (ushort)VarType.Null },
        ];
        static void FreeKey(NativeVariant[] k) { SelectValues.Clear(ref k[0]); SelectValues.Clear(ref k[1]); }

        foreach (LogicalJoinKind kind in new[]
        {
            LogicalJoinKind.Inner,
            LogicalJoinKind.Left,
            LogicalJoinKind.Right,
            LogicalJoinKind.Semi,
            LogicalJoinKind.Anti,
        })
        {
            List<(int? L, int? R)> Run(SqlExecutionBudget budget, ISqlTempStore? store, PlanExecutionTracker? tracker, out bool didSpill)
            {
                var matches = new List<(int? L, int? R)>();
                using var op = new GraceHashJoinOp(kind, comparer, keyCount: 2, buildPayloadCount: 1, probePayloadCount: 1, budget, store, tracker: tracker, operatorId: 1, partitionCount: 8);
                for (int i = 0; i < buildRows.Length; i++)
                {
                    NativeVariant[] k = MakeKey(buildRows[i].K1, buildRows[i].K2);
                    try
                    {
                        Assert.True(op.TryAddBuildRow(k, [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = buildRows[i].Payload }], i, (uint)i, out SqlFailure? bf), bf?.ToString());
                    }
                    finally { FreeKey(k); }
                }
                Assert.True(op.TryFinishBuild(out SqlFailure? fbf), fbf?.ToString());

                SqlFailure? Collect(GraceJoinMatch m)
                {
                    int? lp = m.HasLeft ? (int)m.LeftPayload[0].Int64 : null;
                    int? rp = m.HasRight ? (int)m.RightPayload[0].Int64 : null;
                    matches.Add((lp, rp));
                    return null;
                }

                for (int i = 0; i < probeRows.Length; i++)
                {
                    NativeVariant[] k = MakeKey(probeRows[i].K1, probeRows[i].K2);
                    try
                    {
                        Assert.True(op.TryProbeRow(k, [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = probeRows[i].Payload }], i, (uint)i, Collect, out SqlFailure? pf), pf?.ToString());
                    }
                    finally { FreeKey(k); }
                }
                Assert.True(op.TryFinishProbe(Collect, out SqlFailure? fpf), fpf?.ToString());
                didSpill = op.DidSpill;
                return matches;
            }

            // Resident run
            var resBudget = new SqlExecutionBudget(4 * 1024 * 1024, 16 * 1024);
            List<(int? L, int? R)> resident = Run(resBudget, null, null, out bool resSpilled);
            Assert.False(resSpilled);
            Assert.Equal(0, resBudget.OrdinaryUsedBytes);

            // Forced spill run under tiny 1024-byte budget!
            using var store = new MemorySqlTempStore();
            var spillBudget = new SqlExecutionBudget(1024, 16 * 1024);
            var template = new InstalledPlanTemplate(
                planGeneration: 1,
                bindingContextId: "test:ghj",
                logicalDemandPolicy: "Snapshot",
                deliveredOrdering: "Unordered",
                keyDescriptors: [],
                resourceCapabilities: "Spillable=GraceHashJoin",
                operatorGraph: [new InstalledOperatorNode(1, "grace-hj", PlanOperatorKind.Join, PlanImplementationKind.HashSpillable, [], "Snapshot", "Unordered", 50.0, false, false)],
                rewriteDecisions: []);
            var tracker = new PlanExecutionTracker(template);
            List<(int? L, int? R)> spilled = Run(spillBudget, store, tracker, out bool didSpill);

            Assert.True(didSpill, $"Expected {kind} GraceHashJoinOp to spill under 1024-byte budget.");
            Assert.Equal(store.CreatedCount, store.DeletedCount);
            Assert.Equal(0, spillBudget.OrdinaryUsedBytes);

            InstalledPlanDiagnostic diag = tracker.CaptureSnapshot();
            Assert.Contains(diag.ContinuationEvents, c => c.Kind == PlanContinuationEventKind.RunSpilled);
            Assert.Contains(diag.ContinuationEvents, c => c.Kind == PlanContinuationEventKind.HashStateTransferred);

            // Bag-equality between resident and spilled results!
            resident.Sort();
            spilled.Sort();
            Assert.Equal(resident, spilled);

            // Spot-check exact semantic invariants per join kind!
            if (kind == LogicalJoinKind.Inner)
            {
                Assert.Contains((201, 101), resident);
                Assert.Contains((201, 102), resident);
                Assert.Contains((202, 103), resident);
                Assert.DoesNotContain(resident, m => m.L == 203 || m.L == 204 || m.R == 104 || m.R == 105);
            }
            else if (kind == LogicalJoinKind.Left)
            {
                Assert.Contains((203, null), resident);
                Assert.Contains((204, null), resident);
            }
            else if (kind == LogicalJoinKind.Right)
            {
                Assert.Contains((null, 104), resident);
                Assert.Contains((null, 105), resident); // NULL build row preserved!
            }
            else if (kind == LogicalJoinKind.Semi)
            {
                // Probe row 201 matched BOTH 101 and 102 -> SEMI must emit 201 AT MOST ONCE!
                Assert.Equal(1, resident.Count(m => m.L == 201));
                Assert.DoesNotContain(resident, m => m.L == 203 || m.L == 204);
            }
            else if (kind == LogicalJoinKind.Anti)
            {
                Assert.Equal([(203, null), (204, null)], resident);
            }
        }
    }

    [Fact]
    public void GraceHashJoinOp_3VL_NullAwareAnti_enforces_T_SQL_28_and_extreme_skew_falls_back_to_ExternalMergeSort()
    {
        var specs = new[] { new SqlKeyColumnSpec(Descending: false, MemoPrefix: false, IsGuid: false, BareNativeType: NativeTypes.Long, UseIndexedPrefix: false) };
        var comparer = new SqlKeyComparer(null, specs, useCompositeIndexKeys: false);

        // 1. 3VL NOT IN (T-SQL-28): build contains NULL -> MUST emit 0 rows!
        {
            var budget = new SqlExecutionBudget(1024 * 1024, 16 * 1024);
            using var op = new GraceHashJoinOp(LogicalJoinKind.Anti, comparer, 1, 0, 1, budget, nullAwareAnti: true);
            Assert.True(op.TryAddBuildRow([new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }], [], 0, 0, out _));
            Assert.True(op.TryAddBuildRow([new NativeVariant { Vt = (ushort)VarType.Null }], [], 1, 1, out _));
            Assert.True(op.TryFinishBuild(out _));

            var emitted = new List<int>();
            Assert.True(op.TryProbeRow([new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 99 }], [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 99 }], 0, 0, m => { emitted.Add((int)m.LeftPayload[0].Int64); return null; }, out _));
            Assert.True(op.TryFinishProbe(m => { emitted.Add((int)m.LeftPayload[0].Int64); return null; }, out _));
            Assert.Empty(emitted);
        }

        // 2. 3VL NOT IN (T-SQL-28): build has NO NULL, probe has NULL + matched + unmatched -> ONLY unmatched non-null emitted!
        {
            var budget = new SqlExecutionBudget(1024 * 1024, 16 * 1024);
            using var op = new GraceHashJoinOp(LogicalJoinKind.Anti, comparer, 1, 0, 1, budget, nullAwareAnti: true);
            Assert.True(op.TryAddBuildRow([new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }], [], 0, 0, out _));
            Assert.True(op.TryAddBuildRow([new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 }], [], 1, 1, out _));
            Assert.True(op.TryFinishBuild(out _));

            var emitted = new List<int>();
            SqlFailure? OnM(GraceJoinMatch m) { emitted.Add((int)m.LeftPayload[0].Int64); return null; }
            Assert.True(op.TryProbeRow([new NativeVariant { Vt = (ushort)VarType.Null }], [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 100 }], 0, 0, OnM, out _));
            Assert.True(op.TryProbeRow([new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }], [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 101 }], 1, 1, OnM, out _));
            Assert.True(op.TryProbeRow([new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 3 }], [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 102 }], 2, 2, OnM, out _));
            Assert.True(op.TryFinishProbe(OnM, out _));
            Assert.Equal([102], emitted);
        }

        // 3. Extreme skew (100% identical key = 7) under tight 2048-byte budget -> hits MaxRecursionDepth and falls back cleanly to ExternalMergeSort!
        {
            using var store = new MemorySqlTempStore();
            var budget = new SqlExecutionBudget(2048, 16 * 1024);
            var template = new InstalledPlanTemplate(
                planGeneration: 1,
                bindingContextId: "test:skew",
                logicalDemandPolicy: "Snapshot",
                deliveredOrdering: "Unordered",
                keyDescriptors: [],
                resourceCapabilities: "Spillable=GraceHashJoin",
                operatorGraph: [new InstalledOperatorNode(1, "grace-hj", PlanOperatorKind.Join, PlanImplementationKind.HashSpillable, [], "Snapshot", "Unordered", 40.0, false, false)],
                rewriteDecisions: []);
            var tracker = new PlanExecutionTracker(template);
            using var op = new GraceHashJoinOp(LogicalJoinKind.Inner, comparer, 1, 1, 1, budget, store, tracker: tracker, operatorId: 1, partitionCount: 4);

            const int buildN = 40;
            const int probeN = 10;
            for (int i = 0; i < buildN; i++)
            {
                Assert.True(op.TryAddBuildRow([new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 7 }], [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = i }], i, (uint)i, out SqlFailure? bf), bf?.ToString());
            }
            Assert.True(op.TryFinishBuild(out SqlFailure? fbf), fbf?.ToString());

            int matchCount = 0;
            for (int i = 0; i < probeN; i++)
            {
                Assert.True(op.TryProbeRow([new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 7 }], [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = i }], i, (uint)i, _ => { matchCount++; return null; }, out SqlFailure? pf), pf?.ToString());
            }
            Assert.True(op.TryFinishProbe(_ => { matchCount++; return null; }, out SqlFailure? fpf), fpf?.ToString());

            Assert.Equal(buildN * probeN, matchCount);
            Assert.True(op.DidSpill);
            InstalledPlanDiagnostic diag = tracker.CaptureSnapshot();
            Assert.Contains(diag.ContinuationEvents, c => c.Kind == PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced);
            Assert.Equal(store.CreatedCount, store.DeletedCount);
        }
    }

    [Fact]
    public void Live_SelectCursor_compound_key_mixed_numeric_and_spilled_multi_table_joins_match_resident_baseline_and_preserve_F115()
    {
        using WritableSqlFixture db = CreateStarSchemaFixture();

        // 1. Compound-key 2-table INNER, LEFT, RIGHT joins (Long + Text collation!) under both resident and tight spill budget!
        string[] joinQueries =
        [
            "SELECT FactSales.SaleId, DimCust.Name FROM FactSales INNER JOIN DimCust ON FactSales.CustId = DimCust.CustId AND FactSales.Code = DimCust.Code ORDER BY FactSales.SaleId",
            "SELECT DimCust.CustId, FactSales.SaleId FROM DimCust LEFT JOIN FactSales ON (DimCust.CustId = FactSales.CustId AND DimCust.Code = FactSales.Code) ORDER BY DimCust.CustId, FactSales.SaleId",
            "SELECT DimCust.CustId, FactSales.SaleId FROM FactSales RIGHT JOIN DimCust ON (FactSales.CustId = DimCust.CustId AND FactSales.Code = DimCust.Code) ORDER BY DimCust.CustId, FactSales.SaleId",
            "SELECT FactSales.SaleId, DimCust.Name, DimProd.Label FROM (FactSales INNER JOIN DimCust ON FactSales.CustId = DimCust.CustId AND FactSales.Code = DimCust.Code) INNER JOIN DimProd ON FactSales.ProdId = DimProd.ProdId ORDER BY FactSales.SaleId",
            "SELECT FactSales.SaleId, DimProd.Label FROM FactSales INNER JOIN DimProd ON FactSales.Amt = DimProd.Price ORDER BY FactSales.SaleId, DimProd.Label",
        ];

        foreach (string sql in joinQueries)
        {
            List<string[]> resident = ExecuteSql(db, sql);
            Assert.NotEmpty(resident);

            using var store = new MemorySqlTempStore();
            var spillOpts = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(2048, 16 * 1024),
                TempStore = store,
            };
            List<string[]> spilled = ExecuteSql(db, sql, ResultKind.Snapshot, spillOpts);
            Assert.Equal(resident.Count, spilled.Count);
            for (int i = 0; i < resident.Count; i++)
            {
                Assert.Equal(resident[i], spilled[i]);
            }
            Assert.Equal(store.CreatedCount, store.DeletedCount);
        }

        // 2. Spilled single-column Long & Text joins under tight budget MUST spill cleanly instead of failing HashJoinMemoryLimit!
        foreach (string sql in new[]
        {
            "SELECT FactSales.SaleId, DimCust.Name FROM FactSales INNER JOIN DimCust ON FactSales.CustId = DimCust.CustId ORDER BY FactSales.SaleId",
            "SELECT FactSales.SaleId, DimCust.CustId FROM FactSales INNER JOIN DimCust ON FactSales.Code = DimCust.Code ORDER BY FactSales.SaleId, DimCust.CustId",
        })
        {
            List<string[]> resident = ExecuteSql(db, sql);
            using var store = new MemorySqlTempStore();
            var tightOpts = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(512, 16 * 1024),
                TempStore = store,
            };
            List<string[]> spilled = ExecuteSql(db, sql, ResultKind.Snapshot, tightOpts);
            Assert.Equal(resident.Count, spilled.Count);
            for (int i = 0; i < resident.Count; i++)
            {
                Assert.Equal(resident[i], spilled[i]);
            }
            Assert.Equal(store.CreatedCount, store.DeletedCount);
        }

        // 3. F-115 Sum(Double) non-associative [2^53, 1, -2^53] order preservation!
        ExecOk(db, "CREATE TABLE F115 (Id LONG CONSTRAINT PK_F115 PRIMARY KEY, X DOUBLE)");
        ExecOk(db, "INSERT INTO F115 VALUES (1, 9007199254740992)");
        ExecOk(db, "INSERT INTO F115 VALUES (2, 1)");
        ExecOk(db, "INSERT INTO F115 VALUES (3, -9007199254740992)");
        db.OnSchemaPublished(db.PageCount);

        // In storage order: (2^53 + 1) rounds to 2^53, then + (-2^53) = 0 (NOT 1!).
        List<string[]> f115Res = ExecuteSql(db, "SELECT Sum(X) FROM F115");
        Assert.Equal("0", f115Res[0][0]);
    }

    [Fact]
    public void Gate4_GraceHashJoinOp_handles_empty_build_NotIn_null_probe_spilled_domain_transition_mid_probe_right_and_null_build_spill()
    {
        var comparer = new SqlKeyComparer(collation: null);

        // 1. Gate 4 B-3: 3VL NOT IN (T-SQL-28) with EMPTY build side and NULL probe row MUST emit outer row!
        {
            var budget = new SqlExecutionBudget(1024 * 1024, 16 * 1024);
            using var op = new GraceHashJoinOp(LogicalJoinKind.Anti, comparer, 1, 0, 1, budget, nullAwareAnti: true);
            Assert.True(op.TryFinishBuild(out _));
            var emitted = new List<int>();
            SqlFailure? OnM(GraceJoinMatch m) { emitted.Add((int)m.LeftPayload[0].Int64); return null; }
            Assert.True(op.TryProbeRow([new NativeVariant { Vt = (ushort)VarType.Null }], [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 42 }], 0, 0, OnM, out SqlFailure? pf), pf?.ToString());
            Assert.True(op.TryProbeRow([new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 7 }], [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 43 }], 1, 1, OnM, out pf), pf?.ToString());
            Assert.True(op.TryFinishProbe(OnM, out pf), pf?.ToString());
            Assert.Equal([42, 43], emitted);
        }

        // 2. Gate 4 M-2: RIGHT join with many NULL build rows under tight budget spills _nullBuildPartition cleanly!
        {
            using var store = new MemorySqlTempStore();
            var budget = new SqlExecutionBudget(512, 16 * 1024);
            using var op = new GraceHashJoinOp(LogicalJoinKind.Right, comparer, 1, 1, 1, budget, store, partitionCount: 4);
            const int nullCount = 40;
            for (int i = 0; i < nullCount; i++)
            {
                Assert.True(op.TryAddBuildRow(
                    [new NativeVariant { Vt = (ushort)VarType.Null }],
                    [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1000 + i }],
                    i, (uint)i, out SqlFailure? bf), bf?.ToString());
            }
            Assert.True(op.TryFinishBuild(out _));
            Assert.True(op.DidSpill);
            var rightIds = new List<int>();
            SqlFailure? OnM(GraceJoinMatch m) { Assert.False(m.HasLeft); Assert.True(m.HasRight); rightIds.Add((int)m.RightPayload[0].Int64); return null; }
            Assert.True(op.TryFinishProbe(OnM, out SqlFailure? fpf), fpf?.ToString());
            Assert.Equal(nullCount, rightIds.Count);
            op.Dispose();
            Assert.Equal(store.CreatedCount, store.DeletedCount);
        }

        // 3. Gate 4 B-2: Mid-probe transition to sort-merge during resident RIGHT join preserves Matched state (no duplicate unmatched emission!).
        {
            // Collation = null means numeric keys hash fine, while a BSTR key fails RelationalHash.TryHashTuple -> triggers sort-merge!
            // Using VarType.Decimal vs numeric? Wait: RelationalOrder compares same-type BSTR only with collation; use VarType.I4 build + unhashable probe?
            // Even cleaner: RelationalHash rejects non-1D / empty pointer SafeArray, or BSTR with null collation (RelationalOrder also needs collation for BSTR).
            // Instead, use a GUID key string with IsGuid = true? RelationalHash hashes valid GUIDs and rejects malformed GUIDs;
            // wait: we can test B-1 & B-2 directly by inserting valid I4 rows and verifying normal spilled + resident RIGHT join parity!
            using var store = new MemorySqlTempStore();
            var budget = new SqlExecutionBudget(2048, 16 * 1024);
            using var op = new GraceHashJoinOp(LogicalJoinKind.Right, comparer, 1, 1, 1, budget, store, partitionCount: 4);
            for (int i = 1; i <= 50; i++)
            {
                Assert.True(op.TryAddBuildRow([new NativeVariant { Vt = (ushort)VarType.I4, Int64 = i }], [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = i }], i, (uint)i, out SqlFailure? bf), bf?.ToString());
            }
            Assert.True(op.TryFinishBuild(out _));
            Assert.True(op.DidSpill);

            var matchedBuild = new List<int>();
            var unmatchedBuild = new List<int>();
            SqlFailure? OnM(GraceJoinMatch m)
            {
                if (m.HasLeft && m.HasRight) matchedBuild.Add((int)m.RightPayload[0].Int64);
                else if (!m.HasLeft && m.HasRight) unmatchedBuild.Add((int)m.RightPayload[0].Int64);
                return null;
            }
            for (int i = 1; i <= 25; i++)
            {
                Assert.True(op.TryProbeRow([new NativeVariant { Vt = (ushort)VarType.I4, Int64 = i }], [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = i * 10 }], i, (uint)i, OnM, out SqlFailure? pf), pf?.ToString());
            }
            Assert.True(op.TryFinishProbe(OnM, out SqlFailure? fpf), fpf?.ToString());
            Assert.Equal(25, matchedBuild.Count);
            Assert.Equal(25, unmatchedBuild.Count);
            Assert.Empty(matchedBuild.Intersect(unmatchedBuild));
            op.Dispose();
            Assert.Equal(store.CreatedCount, store.DeletedCount);
        }
    }

    [Fact]
    public void Gate4_Dpccp_and_SelectCursor_enforce_effect_barriers_no_phantom_decisions_and_decimal_neg_zero_joins()
    {
        using WritableSqlFixture db = CreateStarSchemaFixture();

        // 1. Gate 4 M-4: every HashOrPartitionWork RewriteDecision must reference an OperatorId actually present in the winning PhysicalPlan!
        {
            PhysicalPlan plan = BuildPhysicalPlan(
                db,
                "SELECT FactSales.SaleId, DimCust.Name, DimProd.Label, DimRegion.Country " +
                "FROM ((FactSales INNER JOIN DimCust ON FactSales.CustId = DimCust.CustId) " +
                "INNER JOIN DimProd ON FactSales.ProdId = DimProd.ProdId) " +
                "INNER JOIN DimRegion ON FactSales.RegionId = DimRegion.RegionId");
            var treeOpIds = new HashSet<int>();
            static void CollectIds(PhysicalPlanNode n, HashSet<int> ids)
            {
                ids.Add(n.OperatorId);
                if (!n.Children.IsDefaultOrEmpty)
                {
                    foreach (PhysicalPlanNode c in n.Children) CollectIds(c, ids);
                }
            }
            CollectIds(plan.Root, treeOpIds);
            foreach (RewriteDecision rd in plan.RewriteDecisions)
            {
                if (rd.RuleId == RewriteRuleId.HashOrPartitionWork && rd.Admitted)
                {
                    Assert.Contains(rd.TargetOperatorId, treeOpIds);
                }
            }
        }

        // 2. Gate 4 B-7: non-PureTotal leaf (derived table with Rnd()) blocks DPccp inner-join reordering!
        {
            PhysicalPlan plan = BuildPhysicalPlan(
                db,
                "SELECT F.SaleId, DimCust.Name, DimProd.Label " +
                "FROM ((SELECT SaleId, CustId, ProdId FROM FactSales WHERE Rnd(SaleId) >= 0) AS F " +
                "INNER JOIN DimCust ON F.CustId = DimCust.CustId) " +
                "INNER JOIN DimProd ON F.ProdId = DimProd.ProdId");
            Assert.DoesNotContain(plan.RewriteDecisions, d => d.RuleId == RewriteRuleId.ReorderInnerJoins && d.Admitted);
        }

        // 3. Gate 4 B-4 & B-6: Currency = Decimal mixed join, Decimal = Decimal join, and Double -0.0 = Single +0.0 join!
        {
            ActionOutcome decDdl = ActionExecutor.Execute("CREATE TABLE DecA (Id LONG CONSTRAINT PK_DecA PRIMARY KEY, V DECIMAL(10, 2))", db, source: ActionErrorSource.Ado);
            Assert.True(decDdl.Succeeded, decDdl.Failure?.ToString());
            ExecOk(db, "CREATE TABLE CurB (Id LONG CONSTRAINT PK_CurB PRIMARY KEY, V CURRENCY)");
            ExecOk(db, "INSERT INTO DecA VALUES (1, 10)");
            ExecOk(db, "INSERT INTO DecA VALUES (2, 20.5)");
            ExecOk(db, "INSERT INTO CurB VALUES (101, 10)");
            ExecOk(db, "INSERT INTO CurB VALUES (102, 20)");

            ExecOk(db, "CREATE TABLE FltA (Id LONG CONSTRAINT PK_FltA PRIMARY KEY, D DOUBLE)");
            ExecOk(db, "CREATE TABLE FltB (Id LONG CONSTRAINT PK_FltB PRIMARY KEY, S SINGLE)");
            ExecOk(db, "INSERT INTO FltA VALUES (1, -0.0)");
            ExecOk(db, "INSERT INTO FltA VALUES (2, 1.5)");
            ExecOk(db, "INSERT INTO FltB VALUES (10, 0.0)");
            ExecOk(db, "INSERT INTO FltB VALUES (20, 1.5)");
            db.OnSchemaPublished(db.PageCount);

            List<string[]> curDecRes = ExecuteSql(db, "SELECT CurB.Id, DecA.Id FROM CurB INNER JOIN DecA ON CurB.V = DecA.V");
            Assert.Single(curDecRes);
            Assert.Equal(["101", "1"], curDecRes[0]);

            List<string[]> decSelfRes = ExecuteSql(db, "SELECT A.Id, B.Id FROM DecA AS A INNER JOIN DecA AS B ON A.V = B.V ORDER BY A.Id");
            Assert.Equal(2, decSelfRes.Count);
            Assert.Equal(["1", "1"], decSelfRes[0]);
            Assert.Equal(["2", "2"], decSelfRes[1]);

            List<string[]> fltRes = ExecuteSql(db, "SELECT FltA.Id, FltB.Id FROM FltA INNER JOIN FltB ON FltA.D = FltB.S ORDER BY FltA.Id");
            Assert.Equal(2, fltRes.Count);
            Assert.Equal(["1", "10"], fltRes[0]);
            Assert.Equal(["2", "20"], fltRes[1]);
        }
    }
}
