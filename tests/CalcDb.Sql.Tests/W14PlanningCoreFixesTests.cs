using System.Runtime.InteropServices;

using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Specialization;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave R3 Track A core <c>Planning/</c> fixes (<c>C-1</c>–<c>C-4</c>, Book v1.3 <c>RC-66</c>, II-11 §§3, 33–34):
/// <list type="bullet">
/// <item><c>C-1</c>: <see cref="LogicalOptimizerOptions.EnableSubqueryUnnesting"/> defaults to <see langword="false"/>.</item>
/// <item><c>C-2</c>: Derived/projected join-key type resolution for <c>INLJ</c>/<c>MergeJoin</c>, symmetric 2-table <c>INNER</c>
/// join pricing, comma-join <c>WHERE</c> absorption, <c>PureTotal</c>-before-<c>PureFallible</c> transitive insertion, and
/// <see cref="IndexStatistics.EstimatedNdv"/> cardinality for joins and <c>GROUP BY</c>.</item>
/// <item><c>C-3</c>: Parameterized <see cref="AccessPathSelector"/> producing <see cref="SargableBoundSpec"/>s for
/// <c>IndexSeek</c> / <c>MultiIndexSeek</c> / <c>CoveringIndexScan</c>.</item>
/// <item><c>C-4</c>: <see cref="SemanticContract"/> <see cref="TieOrderPolicy"/> &amp; <see cref="RepresentativeSpellingPolicy"/>
/// classification plus <see cref="SqlExecutionOptions.CreateOnDemand"/> decoupling from legacy forced <c>UseSpill</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class W14PlanningCoreFixesTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    /// <summary>
    /// Wraps an <see cref="ISqlDatabase"/> to expose synthetic catalog row counts and per-index
    /// <see cref="PhysicalIndex.UniqueEntryCount"/> values without physically inserting hundreds of thousands of rows.
    /// </summary>
    private sealed class ScaledStatsSqlDatabase(
        ISqlDatabase inner,
        Dictionary<string, (uint RowCount, Dictionary<int, uint> IndexUniqueCounts)> overrides) : ISqlDatabase
    {
        public TableDefinition? Table(string name)
        {
            TableDefinition? raw = inner.Table(name);
            if (raw is null || !overrides.TryGetValue(name, out var ov))
            {
                return raw;
            }
            var scaledIndexes = new List<PhysicalIndex>(raw.PhysicalIndexes.Count);
            for (int i = 0; i < raw.PhysicalIndexes.Count; i++)
            {
                PhysicalIndex pi = raw.PhysicalIndexes[i];
                uint unique = ov.IndexUniqueCounts.TryGetValue(pi.Number, out uint u) ? u : pi.UniqueEntryCount;
                scaledIndexes.Add(pi with { UniqueEntryCount = unique, EntryCount = ov.RowCount });
            }
            return raw with { RowCount = ov.RowCount, PhysicalIndexes = scaledIndexes };
        }

        public bool IsQuery(string name) => inner.IsQuery(name);
        public string? SavedSelectSql(string name) => inner.SavedSelectSql(name);
        public RowReader? OpenRows(TableDefinition table, out string? failure) => inner.OpenRows(table, out failure);
        public IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure) => inner.OpenIndex(table, index, out failure);
        public ExpressionContext Context => inner.Context;
        public bool IsSystemTable(string name, TableDefinition table) => inner.IsSystemTable(name, table);
        public IReadOnlyList<ComplexColumnInfo>? ComplexColumns(string tableName, TableDefinition table, out string? failure) =>
            inner.ComplexColumns(tableName, table, out failure);
        public TableDefinition? OpenComplexFlatTable(int flatTableId, out string? failure) =>
            inner.OpenComplexFlatTable(flatTableId, out failure);
    }

    private static void ExecOk(WritableSqlFixture db, string sql)
    {
        ActionOutcome res = ActionExecutor.Execute(sql, db, options: 128);
        Assert.True(res.Succeeded, $"SQL failed: {sql}\n{res.Failure}");
    }

    private static PhysicalPlan BuildPhysicalPlan(
        ISqlDatabase db,
        string sql,
        ResultKind kind = ResultKind.Snapshot,
        WorkloadFamily workload = WorkloadFamily.BulkSqlResidentOrSpilled,
        LogicalOptimizerOptions? optimizerOptions = null)
    {
        using BoundSelect? bound = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.True(bound is not null && bf is null, $"Bind failed for '{sql}': {bf}");
        OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(bound!, db, kind), optimizerOptions);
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

    private static WritableSqlFixture CreateBaseFixture()
    {
        var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Shareholders (HolderId LONG CONSTRAINT PK_Shareholders PRIMARY KEY, HolderName TEXT(40), RegionId LONG)");
        ExecOk(db, "CREATE TABLE Holdings (HoldingId LONG CONSTRAINT PK_Holdings PRIMARY KEY, HolderId LONG, Shares LONG, SecurityCode TEXT(20))");
        ExecOk(db, "CREATE INDEX IX_Holdings_HolderId ON Holdings (HolderId)");
        ExecOk(db, "CREATE INDEX IX_Holdings_Code ON Holdings (SecurityCode)");

        ExecOk(db, "CREATE TABLE A (Id LONG CONSTRAINT PK_A PRIMARY KEY, X LONG, Code TEXT(20))");
        ExecOk(db, "CREATE TABLE B (BId LONG CONSTRAINT PK_B PRIMARY KEY, AId LONG, Val LONG)");
        ExecOk(db, "CREATE INDEX IX_B_AId ON B (AId)");

        for (int i = 1; i <= 20; i++)
        {
            ExecOk(db, $"INSERT INTO Shareholders VALUES ({i}, 'Holder{i}', {(i % 4) + 1})");
            ExecOk(db, $"INSERT INTO Holdings VALUES ({i}, {(i % 5) + 1}, {i * 100}, 'SEC{i % 6}')");
            ExecOk(db, $"INSERT INTO A VALUES ({i}, {i}, 'C{i % 5}')");
            ExecOk(db, $"INSERT INTO B VALUES ({i}, {(i % 10) + 1}, {i * 10})");
        }
        db.OnSchemaPublished(db.PageCount);
        return db;
    }

    // =========================================================================
    // C-1: Gate LogicalOptimizer.UnnestSubqueries off by default
    // =========================================================================

    [Fact]
    public void C1_EnableSubqueryUnnesting_defaults_to_false_and_preserves_LogicalSubqueryApply()
    {
        Assert.False(new LogicalOptimizerOptions().EnableSubqueryUnnesting);

        using WritableSqlFixture db = CreateBaseFixture();

        string[] subquerySqls =
        [
            "SELECT HolderId FROM Shareholders WHERE EXISTS (SELECT 1 FROM Holdings WHERE Holdings.HolderId = Shareholders.HolderId)",
            "SELECT HolderId FROM Shareholders WHERE NOT EXISTS (SELECT 1 FROM Holdings WHERE Holdings.HolderId = Shareholders.HolderId)",
            "SELECT HolderId FROM Shareholders WHERE HolderId IN (SELECT HolderId FROM Holdings)",
            "SELECT HolderId FROM Shareholders WHERE HolderId NOT IN (SELECT HolderId FROM Holdings)",
            "SELECT HolderId, (SELECT Count(*) FROM Holdings WHERE Holdings.HolderId = Shareholders.HolderId) AS Cnt FROM Shareholders",
        ];

        foreach (string sql in subquerySqls)
        {
            using BoundSelect? bound = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
            Assert.True(bound is not null && bf is null, $"Bind failed for '{sql}': {bf}");

            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(bound!, db));
            LogicalSubqueryApply apply = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalSubqueryApply>());
            Assert.Empty(opt.Plan.EnumerateNodes().OfType<LogicalJoin>());
            Assert.Contains(
                opt.RewriteDecisions,
                d => d.RuleId == RewriteRuleId.DecorrelateOrMemoizeNestedQuery
                    && !d.Admitted
                    && d.TargetOperatorId == apply.NodeId);
        }
    }

    // =========================================================================
    // C-2: Derived/aggregate join key -> INLJ, 2-table symmetric INNER pricing,
    //      comma-join WHERE absorption, PureTotal-before-PureFallible, NDV stats
    // =========================================================================

    [Fact]
    public void C2_Derived_aggregate_880_rows_joining_447385_indexed_PK_plans_INLJ_in_both_orientations()
    {
        using WritableSqlFixture rawDb = CreateBaseFixture();
        TableDefinition holdingsDef = rawDb.Table("Holdings")!;
        TableDefinition shareholdersDef = rawDb.Table("Shareholders")!;

        int holdingsHolderIdxNum = holdingsDef.PhysicalIndexes
            .Single(pi => pi.Columns.Count == 1 && pi.Columns[0].PhysicalNumber == holdingsDef.Columns.Single(c => c.Name == "HolderId").PhysicalNumber)
            .Number;
        int shareholdersPkNum = shareholdersDef.PhysicalIndexes
            .Single(pi => pi.Columns.Count == 1 && pi.Columns[0].PhysicalNumber == shareholdersDef.Columns.Single(c => c.Name == "HolderId").PhysicalNumber)
            .Number;

        var scaledDb = new ScaledStatsSqlDatabase(
            rawDb,
            new Dictionary<string, (uint, Dictionary<int, uint>)>(StringComparer.OrdinalIgnoreCase)
            {
                ["Holdings"] = (50_000u, new Dictionary<int, uint> { [holdingsHolderIdxNum] = 880u }),
                ["Shareholders"] = (447_385u, new Dictionary<int, uint> { [shareholdersPkNum] = 447_385u }),
            });

        // 1. Small derived aggregate on LEFT, huge indexed PK table on RIGHT -> INLJ into Shareholders PK!
        const string derivedLeftSql =
            "SELECT H.HolderId, H.TotalShares, S.HolderName " +
            "FROM (SELECT HolderId, Sum(Shares) AS TotalShares FROM Holdings GROUP BY HolderId) AS H " +
            "INNER JOIN Shareholders AS S ON H.HolderId = S.HolderId";
        PhysicalPlan planLeft = BuildPhysicalPlan(scaledDb, derivedLeftSql);
        PhysicalPlanNode inljLeft = Assert.Single(planLeft.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.IndexedNestedLoopJoin);
        Assert.Equal(shareholdersPkNum, inljLeft.PhysicalIndexNumber);
        Assert.Equal(PhysicalOperatorKind.DerivedScope, inljLeft.Children[0].Kind);
        Assert.Equal(880.0, inljLeft.Children[0].EstimatedRows);
        Assert.Equal("Shareholders", inljLeft.Children[1].SourceName);

        // 2. Huge indexed PK table on LEFT, small PureTotal derived aggregate (Count(*)) on RIGHT ->
        //    symmetric 2-table pricing flips so the 880-row derived aggregate drives INLJ into Shareholders's 447,385-row PK!
        const string derivedRightPureSql =
            "SELECT S.HolderId, S.HolderName, H.HoldCnt " +
            "FROM Shareholders AS S " +
            "INNER JOIN (SELECT HolderId, Count(*) AS HoldCnt FROM Holdings GROUP BY HolderId) AS H " +
            "ON S.HolderId = H.HolderId";
        PhysicalPlan planRight = BuildPhysicalPlan(scaledDb, derivedRightPureSql);
        PhysicalPlanNode inljRight = Assert.Single(planRight.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.IndexedNestedLoopJoin);
        Assert.Equal(shareholdersPkNum, inljRight.PhysicalIndexNumber);
        Assert.Equal(PhysicalOperatorKind.DerivedScope, inljRight.Children[0].Kind);
        Assert.Equal("Shareholders", inljRight.Children[1].SourceName);
        Assert.Contains(planRight.RewriteDecisions, d => d.RuleId == RewriteRuleId.ReorderInnerJoins && d.Admitted);

        // 3. EffectClass barrier check: Sum(Shares) is PureFallible (may overflow), so Shareholders INNER JOIN H(Sum)
        //    MUST NOT reorder across the PureFallible derived leaf!
        const string derivedRightFallibleSql =
            "SELECT S.HolderId, S.HolderName, H.TotalShares " +
            "FROM Shareholders AS S " +
            "INNER JOIN (SELECT HolderId, Sum(Shares) AS TotalShares FROM Holdings GROUP BY HolderId) AS H " +
            "ON S.HolderId = H.HolderId";
        PhysicalPlan planRightFallible = BuildPhysicalPlan(scaledDb, derivedRightFallibleSql);
        Assert.DoesNotContain(planRightFallible.RewriteDecisions, d => d.RuleId == RewriteRuleId.ReorderInnerJoins && d.Admitted);
    }

    [Fact]
    public void C2_Reorderable_2_table_INNER_join_prices_both_orientations_and_respects_barriers()
    {
        using WritableSqlFixture rawDb = CreateBaseFixture();
        TableDefinition aDef = rawDb.Table("A")!;
        TableDefinition bDef = rawDb.Table("B")!;
        int aPk = aDef.PhysicalIndexes[0].Number;
        int bPk = bDef.PhysicalIndexes[0].Number;

        // Big table A (200,000 rows, PK on Id) written on LEFT; tiny table B (50 rows) written on RIGHT.
        var scaledDb = new ScaledStatsSqlDatabase(
            rawDb,
            new Dictionary<string, (uint, Dictionary<int, uint>)>(StringComparer.OrdinalIgnoreCase)
            {
                ["A"] = (200_000u, new Dictionary<int, uint> { [aPk] = 200_000u }),
                ["B"] = (50u, new Dictionary<int, uint> { [bPk] = 50u }),
            });

        // Reorderable 2-table INNER JOIN: MUST flip so B (50 rows) is outer and A (200k PK) is inner INLJ!
        const string innerSql = "SELECT A.Id, B.Val FROM A INNER JOIN B ON A.Id = B.AId";
        PhysicalPlan innerPlan = BuildPhysicalPlan(scaledDb, innerSql);
        PhysicalPlanNode joinNode = Assert.Single(innerPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.IndexedNestedLoopJoin);
        Assert.Equal("B", joinNode.Children[0].SourceName);
        Assert.Equal("A", joinNode.Children[1].SourceName);
        Assert.Equal(aPk, joinNode.PhysicalIndexNumber);
        Assert.Contains(innerPlan.RewriteDecisions, d => d.RuleId == RewriteRuleId.ReorderInnerJoins && d.Admitted);

        // Outer-join barrier: LEFT JOIN MUST NOT flip A and B!
        const string leftSql = "SELECT A.Id, B.Val FROM A LEFT JOIN B ON A.Id = B.AId";
        PhysicalPlan leftPlan = BuildPhysicalPlan(scaledDb, leftSql);
        Assert.DoesNotContain(leftPlan.RewriteDecisions, d => d.RuleId == RewriteRuleId.ReorderInnerJoins && d.Admitted);
        PhysicalPlanNode leftJoinNode = Assert.Single(leftPlan.EnumerateNodes(), n => n.JoinKind == LogicalJoinKind.Left);
        Assert.Equal("A", leftJoinNode.Children[0].SourceName);
        Assert.Equal("B", leftJoinNode.Children[1].SourceName);

        // F-115 order-sensitive aggregate barrier: First() MUST NOT reorder 2-table INNER JOIN!
        const string f115Sql = "SELECT First(A.Code) AS FC FROM A INNER JOIN B ON A.Id = B.AId";
        PhysicalPlan f115Plan = BuildPhysicalPlan(scaledDb, f115Sql);
        Assert.DoesNotContain(f115Plan.RewriteDecisions, d => d.RuleId == RewriteRuleId.ReorderInnerJoins && d.Admitted);
        Assert.Contains(f115Plan.RewriteDecisions, d => d.RuleId == RewriteRuleId.ReorderInnerJoins && !d.Admitted);
    }

    [Fact]
    public void C2_Comma_join_WHERE_absorption_and_PureTotal_before_PureFallible_transitive_insertion()
    {
        using WritableSqlFixture db = CreateBaseFixture();

        // 1. Comma-join WHERE absorption: `A.Id = B.AId` absorbed into InnerJoin; `1 / A.X > 0` stays in Filter above join!
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT A.Id, B.Val FROM A, B WHERE A.Id = B.AId AND 1 / A.X > 0",
            db,
            out SqlFailure? bf))
        {
            Assert.True(b is not null && bf is null, bf?.ToString());
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db));
            LogicalJoin join = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalJoin>());
            Assert.Equal(LogicalJoinKind.Inner, join.Kind);
            Assert.Contains(join.JoinPredicates, p => p.ExpressionText.Contains("A.Id", StringComparison.OrdinalIgnoreCase) && p.ExpressionText.Contains("B.AId", StringComparison.OrdinalIgnoreCase));

            LogicalFilter filter = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalFilter>());
            Assert.IsType<LogicalJoin>(filter.Child);
            LogicalPredicate remaining = Assert.Single(filter.Predicates);
            Assert.Equal(EffectClass.PureFallible, remaining.Effect);

            Assert.Contains(
                opt.RewriteDecisions,
                d => d.RuleId == RewriteRuleId.PushFilterBelowInnerJoin
                    && d.Admitted
                    && d.PremiseSummary.Contains("CrossJoin -> InnerJoin", StringComparison.Ordinal));
        }

        // 2. Transitive PureTotal insertion BEFORE trailing PureFallible predicate:
        //    `A.Id = B.AId AND A.Id = 5 AND 1 / A.X > 0` derives `B.AId = 5`, inserts BEFORE `1 / A.X > 0`,
        //    and pushes `A.Id = 5` to A and `B.AId = 5` to B while keeping `1 / A.X > 0` above InnerJoin!
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT A.Id, B.Val FROM A, B WHERE A.Id = B.AId AND A.Id = 5 AND 1 / A.X > 0",
            db,
            out SqlFailure? bf))
        {
            Assert.True(b is not null && bf is null, bf?.ToString());
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db));
            LogicalJoin join = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalJoin>());
            Assert.Equal(LogicalJoinKind.Inner, join.Kind);

            LogicalScan scanA = opt.Plan.EnumerateNodes().OfType<LogicalScan>().Single(s => s.TableName == "A");
            LogicalScan scanB = opt.Plan.EnumerateNodes().OfType<LogicalScan>().Single(s => s.TableName == "B");
            Assert.Contains(scanA.PushedPredicates, p => p.ExpressionText.Contains('5', StringComparison.Ordinal));
            Assert.Contains(scanB.PushedPredicates, p => p.IsSynthesized && p.ExpressionText.Contains('5', StringComparison.Ordinal));

            LogicalFilter filter = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalFilter>());
            LogicalPredicate remaining = Assert.Single(filter.Predicates);
            Assert.Equal(EffectClass.PureFallible, remaining.Effect);
        }

        // 3. Guard (`r-par-1/err-where-evaluation-order`): leading fallible `1 / A.X > 0 AND A.Id = B.AId`
        //    MUST NOT hoist or absorb `A.Id = B.AId` past `1 / A.X > 0`!
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT A.Id, B.Val FROM A, B WHERE 1 / A.X > 0 AND A.Id = B.AId",
            db,
            out SqlFailure? bf))
        {
            Assert.True(b is not null && bf is null, bf?.ToString());
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db));
            LogicalJoin join = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalJoin>());
            Assert.Equal(LogicalJoinKind.Cross, join.Kind);
            Assert.Empty(join.JoinPredicates);

            LogicalFilter filter = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalFilter>());
            Assert.Equal(2, filter.Predicates.Length);
        }
    }

    [Fact]
    public void C2_IndexStatistics_EstimatedNdv_drives_GroupBy_and_Join_cardinality_with_safe_clamping()
    {
        using WritableSqlFixture rawDb = CreateBaseFixture();
        TableDefinition holdingsDef = rawDb.Table("Holdings")!;
        TableDefinition shareholdersDef = rawDb.Table("Shareholders")!;

        int holdingsHolderIdxNum = holdingsDef.PhysicalIndexes
            .Single(pi => pi.Columns.Count == 1 && pi.Columns[0].PhysicalNumber == holdingsDef.Columns.Single(c => c.Name == "HolderId").PhysicalNumber)
            .Number;
        int shareholdersPkNum = shareholdersDef.PhysicalIndexes
            .Single(pi => pi.Columns.Count == 1 && pi.Columns[0].PhysicalNumber == shareholdersDef.Columns.Single(c => c.Name == "HolderId").PhysicalNumber)
            .Number;

        var scaledDb = new ScaledStatsSqlDatabase(
            rawDb,
            new Dictionary<string, (uint, Dictionary<int, uint>)>(StringComparer.OrdinalIgnoreCase)
            {
                ["Holdings"] = (50_000u, new Dictionary<int, uint> { [holdingsHolderIdxNum] = 880u }),
                ["Shareholders"] = (447_385u, new Dictionary<int, uint> { [shareholdersPkNum] = 447_385u }),
            });

        // 1. GROUP BY HolderId uses leading index EstimatedNdv (880), NOT Sqrt(50000) ≈ 223.6!
        PhysicalPlan grpPlan = BuildPhysicalPlan(scaledDb, "SELECT HolderId, Sum(Shares) AS S FROM Holdings GROUP BY HolderId");
        PhysicalPlanNode aggNode = Assert.Single(grpPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.Aggregate);
        Assert.Equal(880.0, aggNode.EstimatedRows);

        // 2. Filtered GROUP BY safely clamps NDV to [1, inputRows] when filter narrows below 880!
        PhysicalPlan filteredGrpPlan = BuildPhysicalPlan(
            scaledDb,
            "SELECT HolderId, Sum(Shares) AS S FROM Holdings WHERE HoldingId = 1 GROUP BY HolderId");
        PhysicalPlanNode filteredAgg = Assert.Single(filteredGrpPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.Aggregate);
        Assert.InRange(filteredAgg.EstimatedRows, 1.0, 2.0);

        // 3. Join cardinality uses leading index NDV (Shareholders PK NDV=447,385 vs Holdings HolderId NDV=880):
        //    (50,000 * 447,385) / max(880, 447,385) == 50,000 (NOT 100,000 from hardcoded 0.5 * rows!).
        PhysicalPlan joinPlan = BuildPhysicalPlan(
            scaledDb,
            "SELECT Holdings.HoldingId, Shareholders.HolderName FROM Holdings INNER JOIN Shareholders ON Holdings.HolderId = Shareholders.HolderId");
        PhysicalPlanNode joinNode = Assert.Single(joinPlan.EnumerateNodes(), n => n.JoinKind == LogicalJoinKind.Inner);
        Assert.Equal(50_000.0, joinNode.EstimatedRows);
    }

    // =========================================================================
    // C-3: Parameterized AccessPathSelector with SargableBoundSpec
    // =========================================================================

    [Fact]
    public void C3_Parameterized_predicates_plan_IndexSeek_MultiIndexSeek_CoveringIndexScan_with_SargableBoundSpecs()
    {
        using WritableSqlFixture rawDb = CreateBaseFixture();
        TableDefinition holdingsDef = rawDb.Table("Holdings")!;
        int pkNum = holdingsDef.PhysicalIndexes
            .Single(pi => pi.Columns.Count == 1 && pi.Columns[0].PhysicalNumber == holdingsDef.Columns.Single(c => c.Name == "HoldingId").PhysicalNumber)
            .Number;
        int codeIdxNum = holdingsDef.PhysicalIndexes
            .Single(pi => pi.Columns.Count == 1 && pi.Columns[0].PhysicalNumber == holdingsDef.Columns.Single(c => c.Name == "SecurityCode").PhysicalNumber)
            .Number;

        var scaledDb = new ScaledStatsSqlDatabase(
            rawDb,
            new Dictionary<string, (uint, Dictionary<int, uint>)>(StringComparer.OrdinalIgnoreCase)
            {
                ["Holdings"] = (10_000u, new Dictionary<int, uint> { [pkNum] = 10_000u, [codeIdxNum] = 500u }),
            });

        // 1. Undeclared `WHERE HoldingId = [p]` (covering PK column only -> CoveringIndexScan with ParameterSlot!)
        PhysicalPlan coverEqPlan = BuildPhysicalPlan(scaledDb, "SELECT HoldingId FROM Holdings WHERE HoldingId = [p]");
        Assert.DoesNotContain(coverEqPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.TableScan);
        PhysicalPlanNode coverSeek = Assert.Single(coverEqPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.CoveringIndexScan);
        SargableBoundSpec eqBound = Assert.Single(coverSeek.SeekBounds);
        Assert.Equal(SargableBoundKind.ParameterSlot, eqBound.Kind);
        Assert.Equal(SargableBoundOperator.Equal, eqBound.Operator);
        Assert.Equal("p", eqBound.ParameterName, ignoreCase: true);
        Assert.Equal(0, eqBound.ParameterIndex);

        // 2. Declared `PARAMETERS [p] Long; SELECT HoldingId, Shares FROM Holdings WHERE HoldingId = [p]` -> IndexSeek!
        PhysicalPlan declEqPlan = BuildPhysicalPlan(
            scaledDb,
            "PARAMETERS [p] Long; SELECT HoldingId, Shares FROM Holdings WHERE HoldingId = [p]");
        Assert.DoesNotContain(declEqPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.TableScan);
        PhysicalPlanNode declSeek = Assert.Single(declEqPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.IndexSeek);
        SargableBoundSpec declBound = Assert.Single(declSeek.SeekBounds);
        Assert.Equal(SargableBoundKind.ParameterSlot, declBound.Kind);
        Assert.Equal(4, declBound.ParameterDaoType); // dbLong

        // 3. Parameterized range: `WHERE HoldingId >= [p1] AND HoldingId <= [p2]` -> IndexSeek with 2 ParameterSlot bounds!
        PhysicalPlan rangePlan = BuildPhysicalPlan(
            scaledDb,
            "SELECT HoldingId, Shares FROM Holdings WHERE HoldingId >= [p1] AND HoldingId <= [p2]");
        Assert.DoesNotContain(rangePlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.TableScan);
        PhysicalPlanNode rangeSeek = Assert.Single(rangePlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.IndexSeek);
        Assert.Equal(2, rangeSeek.SeekBounds.Length);
        Assert.Contains(rangeSeek.SeekBounds, b => b.IsParameter && b.Operator == SargableBoundOperator.GreaterThanOrEqual && string.Equals(b.ParameterName, "p1", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(rangeSeek.SeekBounds, b => b.IsParameter && b.Operator == SargableBoundOperator.LessThanOrEqual && string.Equals(b.ParameterName, "p2", StringComparison.OrdinalIgnoreCase));

        // 4. Parameterized IN-list: `WHERE HoldingId IN ([p1], [p2])` -> MultiIndexSeek with 2 ParameterSlot InListElement bounds!
        PhysicalPlan inPlan = BuildPhysicalPlan(
            scaledDb,
            "SELECT HoldingId, Shares FROM Holdings WHERE HoldingId IN ([p1], [p2])");
        Assert.DoesNotContain(inPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.TableScan);
        PhysicalPlanNode multiSeek = Assert.Single(inPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.MultiIndexSeek);
        Assert.Equal(2, multiSeek.SeekBounds.Length);
        Assert.All(multiSeek.SeekBounds, b =>
        {
            Assert.Equal(SargableBoundKind.ParameterSlot, b.Kind);
            Assert.Equal(SargableBoundOperator.InListElement, b.Operator);
        });

        // 5. Parameterized Text column `WHERE SecurityCode = [p]` -> IndexSeek (matching General collation, NOT CoveringIndexScan since Text is lossy!)
        PhysicalPlan textPlan = BuildPhysicalPlan(
            scaledDb,
            "SELECT SecurityCode FROM Holdings WHERE SecurityCode = [p]");
        Assert.DoesNotContain(textPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.TableScan);
        Assert.DoesNotContain(textPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.CoveringIndexScan);
        PhysicalPlanNode textSeek = Assert.Single(textPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.IndexSeek);
        Assert.Equal(codeIdxNum, textSeek.PhysicalIndexNumber);
        SargableBoundSpec textBound = Assert.Single(textSeek.SeekBounds);
        Assert.True(textBound.IsParameter);

        // 6. Guard (`r-par-1/err-where-evaluation-order`): `WHERE 1 / Shares > 0 AND HoldingId = [p]`
        //    MUST NOT seek HoldingId = [p] past earlier fallible `1 / Shares > 0`!
        PhysicalPlan guardedPlan = BuildPhysicalPlan(
            scaledDb,
            "SELECT HoldingId, Shares FROM Holdings WHERE 1 / Shares > 0 AND HoldingId = [p]");
        Assert.Contains(guardedPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.TableScan);
    }

    // =========================================================================
    // C-4: SemanticContract TieOrderPolicy / RepresentativeSpellingPolicy &
    //      SqlExecutionOptions.CreateOnDemand decoupling
    // =========================================================================

    [Fact]
    public void C4_SemanticContract_classifies_TieOrderPolicy_and_RepresentativeSpellingPolicy_deterministically()
    {
        using WritableSqlFixture db = CreateBaseFixture();

        // 1. ORDER BY includes PK -> ArbitraryTies (no ties possible!)
        using (BoundSelect? b = BoundSelect.Prepare("SELECT HolderId, RegionId FROM Shareholders ORDER BY RegionId, HolderId", db, out SqlFailure? f))
        {
            Assert.Null(f);
            SemanticContract contract = SemanticContractClassifier.ClassifySelect(b!, ResultKind.Snapshot);
            Assert.Equal(TieOrderPolicy.ArbitraryTies, contract.TieOrder);
            Assert.Equal(RepresentativeSpellingPolicy.AnyInputRepresentative, contract.RepresentativeSpelling);
        }

        // 2. Non-unique ORDER BY on Snapshot -> ExactAceQuicksortIfResident
        using (BoundSelect? b = BoundSelect.Prepare("SELECT HolderId, RegionId FROM Shareholders ORDER BY RegionId", db, out SqlFailure? f))
        {
            Assert.Null(f);
            SemanticContract snap = SemanticContractClassifier.ClassifySelect(b!, ResultKind.Snapshot);
            Assert.Equal(TieOrderPolicy.ExactAceQuicksortIfResident, snap.TieOrder);
        }

        // 3. Indexed ASC / DESC ORDER BY on single-table Dynaset (without TOP) -> PreserveStorageTies / ReverseStorageTies
        using (BoundSelect? bAsc = BoundSelect.Prepare("SELECT HoldingId, HolderId FROM Holdings ORDER BY HolderId ASC", db, out SqlFailure? f1))
        using (BoundSelect? bDesc = BoundSelect.Prepare("SELECT HoldingId, HolderId FROM Holdings ORDER BY HolderId DESC", db, out SqlFailure? f2))
        {
            Assert.Null(f1);
            Assert.Null(f2);
            Assert.Equal(TieOrderPolicy.PreserveStorageTies, SemanticContractClassifier.ClassifySelect(bAsc!, ResultKind.Dynaset).TieOrder);
            Assert.Equal(TieOrderPolicy.ReverseStorageTies, SemanticContractClassifier.ClassifySelect(bDesc!, ResultKind.Dynaset).TieOrder);
        }

        // 4. Joined ORDER BY with ties: Snapshot -> ExactAceQuicksortIfResident; Dynaset -> ArbitraryTies (RC66-AD-01)
        using (BoundSelect? bJoin = BoundSelect.Prepare(
            "SELECT A.Code, A.Id, B.BId FROM A INNER JOIN B ON A.Id = B.AId ORDER BY A.Code ASC",
            db,
            out SqlFailure? f))
        {
            Assert.Null(f);
            Assert.Equal(TieOrderPolicy.ExactAceQuicksortIfResident, SemanticContractClassifier.ClassifySelect(bJoin!, ResultKind.Snapshot).TieOrder);
            Assert.Equal(TieOrderPolicy.ArbitraryTies, SemanticContractClassifier.ClassifySelect(bJoin!, ResultKind.Dynaset).TieOrder);
        }

        // 5. RepresentativeSpellingPolicy: single-table General Snapshot GROUP BY / DISTINCT -> RecordedAceQuicksortRepresentative;
        //    joined GROUP BY / DISTINCT -> AnyInputRepresentative (RC66-AD-07)
        using (BoundSelect? bSingleGrp = BoundSelect.Prepare("SELECT SecurityCode, Count(*) AS C FROM Holdings GROUP BY SecurityCode", db, out SqlFailure? f1))
        using (BoundSelect? bSingleDist = BoundSelect.Prepare("SELECT DISTINCT SecurityCode FROM Holdings", db, out SqlFailure? f2))
        using (BoundSelect? bJoinGrp = BoundSelect.Prepare("SELECT A.Code, Count(*) AS C FROM A INNER JOIN B ON A.Id = B.AId GROUP BY A.Code", db, out SqlFailure? f3))
        {
            Assert.Null(f1);
            Assert.Null(f2);
            Assert.Null(f3);
            Assert.Equal(RepresentativeSpellingPolicy.RecordedAceQuicksortRepresentative, SemanticContractClassifier.ClassifySelect(bSingleGrp!, ResultKind.Snapshot).RepresentativeSpelling);
            Assert.Equal(RepresentativeSpellingPolicy.RecordedAceQuicksortRepresentative, SemanticContractClassifier.ClassifySelect(bSingleDist!, ResultKind.Snapshot).RepresentativeSpelling);
            Assert.Equal(RepresentativeSpellingPolicy.AnyInputRepresentative, SemanticContractClassifier.ClassifySelect(bJoinGrp!, ResultKind.Snapshot).RepresentativeSpelling);
            Assert.Equal(RepresentativeSpellingPolicy.AnyInputRepresentative, SemanticContractClassifier.ClassifySelect(bSingleGrp!, ResultKind.Dynaset).RepresentativeSpelling);
        }
    }

    [Fact]
    public void C4_CreateOnDemand_preserves_resident_ACE_ties_and_spelling_with_zero_temp_files_until_overflow()
    {
        Assert.False(new SqlExecutionOptions().OnDemandSpillOnly);

        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE TieItems (Id LONG CONSTRAINT PK_TI PRIMARY KEY, Grp LONG, Tag TEXT(20))");
        // Insert 32 rows (>= 16 triggers ACE Hoare quicksort tie permutation on Snapshot + case-variant spelling,
        // and 32 * 48 = 1,536 bytes > 1,024-byte tiny budget triggers on-demand spill below!)
        for (int i = 1; i <= 32; i++)
        {
            string tag = (i % 3) switch
            {
                0 => $"'Alpha{i % 4}'",
                1 => $"'ALPHA{i % 4}'",
                _ => $"'alpha{i % 4}'",
            };
            ExecOk(db, $"INSERT INTO TieItems VALUES ({i}, {i % 3}, {tag})");
        }
        db.OnSchemaPublished(db.PageCount);

        // 1. Small resident query under 64 MiB CreateOnDemand:
        //    - MUST match default resident (`options: null`) row-for-row AND tie-for-tie AND spelling-for-spelling!
        //    - MUST NOT materialize LazySqlTempStore (0 temp files created)!
        int factoryCalls = 0;
        SqlExecutionOptions onDemand = SqlExecutionOptions.CreateOnDemand(
            budgetBytes: SqlExecutionOptions.DefaultOnDemandBudgetBytes,
            lazyTempStoreFactory: () =>
            {
                factoryCalls++;
                return new MemorySqlTempStore();
            });
        Assert.True(onDemand.OnDemandSpillOnly);
        LazySqlTempStore lazyStore = Assert.IsType<LazySqlTempStore>(onDemand.TempStore);

        const string tieOrderSql = "SELECT Id, Grp, Tag FROM TieItems ORDER BY Grp ASC";
        List<string[]> residentOrder = ExecuteSql(db, tieOrderSql, ResultKind.Snapshot, options: null);
        List<string[]> onDemandOrder = ExecuteSql(db, tieOrderSql, ResultKind.Snapshot, options: onDemand);
        Assert.Equal(residentOrder.Count, onDemandOrder.Count);
        for (int i = 0; i < residentOrder.Count; i++)
        {
            Assert.Equal(residentOrder[i], onDemandOrder[i]);
        }

        const string spellingSql = "SELECT Tag, Count(*) AS C FROM TieItems GROUP BY Tag ORDER BY Tag";
        List<string[]> residentSpelling = ExecuteSql(db, spellingSql, ResultKind.Snapshot, options: null);
        List<string[]> onDemandSpelling = ExecuteSql(db, spellingSql, ResultKind.Snapshot, options: onDemand);
        Assert.Equal(residentSpelling.Count, onDemandSpelling.Count);
        for (int i = 0; i < residentSpelling.Count; i++)
        {
            Assert.Equal(residentSpelling[i], onDemandSpelling[i]);
        }

        Assert.Equal(0, factoryCalls);
        Assert.False(lazyStore.IsMaterialized);
        Assert.Empty(lazyStore.RegisteredFiles);
        lazyStore.Dispose();
        Assert.Equal(0, factoryCalls);

        // 2. When estimated resident state DOES exceed a tiny on-demand budget (1,024 bytes),
        //    CreateOnDemand spills on demand, materializes the lazy temp store once, and cleans up all temp files!
        int overflowFactoryCalls = 0;
        MemorySqlTempStore? createdStore = null;
        SqlExecutionOptions tinyOnDemand = SqlExecutionOptions.CreateOnDemand(
            budgetBytes: 1024,
            lazyTempStoreFactory: () =>
            {
                overflowFactoryCalls++;
                createdStore = new MemorySqlTempStore();
                return createdStore;
            });
        using var tinyLazy = Assert.IsType<LazySqlTempStore>(tinyOnDemand.TempStore);
        List<string[]> spilledOrder = ExecuteSql(db, tieOrderSql, ResultKind.Snapshot, options: tinyOnDemand);
        Assert.Equal(32, spilledOrder.Count);
        // Verify sorted Grp ASC invariant holds across spilled output
        for (int i = 1; i < spilledOrder.Count; i++)
        {
            Assert.True(int.Parse(spilledOrder[i - 1][1]) <= int.Parse(spilledOrder[i][1]));
        }
        Assert.Equal(1, overflowFactoryCalls);
        Assert.True(tinyLazy.IsMaterialized);
        Assert.NotNull(createdStore);
        Assert.True(createdStore!.CreatedCount > 0);
        Assert.Equal(createdStore.CreatedCount, createdStore.DeletedCount);
    }

    // =========================================================================
    // Gate 4 Regression Guards: B-2, M-1, M-2, M-3, M-4, and m-2
    // =========================================================================

    [Fact]
    public void Gate4_regression_guards_B2_M1_M2_M3_M4_and_m2()
    {
        using WritableSqlFixture rawDb = CreateBaseFixture();
        TableDefinition holdingsDef = rawDb.Table("Holdings")!;
        int pkNum = holdingsDef.PhysicalIndexes
            .Single(pi => pi.Columns.Count == 1 && pi.Columns[0].PhysicalNumber == holdingsDef.Columns.Single(c => c.Name == "HoldingId").PhysicalNumber)
            .Number;
        int codeIdxNum = holdingsDef.PhysicalIndexes
            .Single(pi => pi.Columns.Count == 1 && pi.Columns[0].PhysicalNumber == holdingsDef.Columns.Single(c => c.Name == "SecurityCode").PhysicalNumber)
            .Number;
        TableDefinition shDef = rawDb.Table("Shareholders")!;
        int shPkNum = shDef.PhysicalIndexes[0].Number;

        var scaledDb = new ScaledStatsSqlDatabase(
            rawDb,
            new Dictionary<string, (uint, Dictionary<int, uint>)>(StringComparer.OrdinalIgnoreCase)
            {
                ["Holdings"] = (10_000u, new Dictionary<int, uint> { [pkNum] = 10_000u, [codeIdxNum] = 500u }),
                ["Shareholders"] = (10_000u, new Dictionary<int, uint> { [shPkNum] = 10_000u }),
            });

        // 1. B-2 (correlated outer ref): `WHERE Holdings.HolderId = Shareholders.HolderId` inside EXISTS
        //    MUST NOT turn correlated outer reference `Shareholders.HolderId` into a PureExpression seek bound!
        PhysicalPlan corrPlan = BuildPhysicalPlan(
            scaledDb,
            "SELECT HolderId FROM Shareholders WHERE EXISTS (SELECT 1 FROM Holdings WHERE Holdings.HolderId = Shareholders.HolderId)");
        PhysicalPlanNode subApply = Assert.Single(corrPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.SubqueryApply);
        PhysicalPlanNode innerScan = Assert.Single(
            subApply.Children[1].FormatPlan().Contains("TableScan", StringComparison.Ordinal)
                ? [subApply.Children[1]]
                : Array.Empty<PhysicalPlanNode>());
        Assert.NotNull(innerScan);
        Assert.DoesNotContain(corrPlan.EnumerateNodes(), n => !n.SeekBounds.IsDefaultOrEmpty && n.SeekBounds.Any(static b => b.IsPureExpression));

        // 2. B-2 (mismatched literal domains): `SecurityCode = 123` (Text vs Numeric) and `HoldingId = 'abc'` (Long vs Text)
        //    MUST NOT plan IndexSeek!
        PhysicalPlan textVsNum = BuildPhysicalPlan(scaledDb, "SELECT HoldingId FROM Holdings WHERE SecurityCode = 123");
        Assert.Contains(textVsNum.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.TableScan);
        Assert.DoesNotContain(textVsNum.EnumerateNodes(), n => n.Kind is PhysicalOperatorKind.IndexSeek or PhysicalOperatorKind.CoveringIndexScan);

        PhysicalPlan numVsText = BuildPhysicalPlan(scaledDb, "SELECT HoldingId FROM Holdings WHERE HoldingId = 'abc'");
        Assert.Contains(numVsText.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.TableScan);
        Assert.DoesNotContain(numVsText.EnumerateNodes(), n => n.Kind is PhysicalOperatorKind.IndexSeek or PhysicalOperatorKind.CoveringIndexScan);

        // 3. B-2 (fallible unindexed barrier): `WHERE Shares = [p1] AND HoldingId = [p2]`
        //    `Shares` is unindexed and `!IsPureTotal`, so `HoldingId = [p2]` MUST NOT hoist past it!
        PhysicalPlan unindexedBarrier = BuildPhysicalPlan(
            scaledDb,
            "SELECT HoldingId, Shares FROM Holdings WHERE Shares = [p1] AND HoldingId = [p2]");
        Assert.Contains(unindexedBarrier.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.TableScan);
        Assert.DoesNotContain(unindexedBarrier.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.IndexSeek);

        // 4. B-2 (fallible different-column barrier): `WHERE SecurityCode = [p1] AND HoldingId = [p2]`
        //    MUST NOT hoist `HoldingId = [p2]` past `!IsPureTotal` `SecurityCode = [p1]`!
        PhysicalPlan diffColBarrier = BuildPhysicalPlan(
            scaledDb,
            "SELECT HoldingId, SecurityCode FROM Holdings WHERE SecurityCode = [p1] AND HoldingId = [p2]");
        PhysicalPlanNode codeOnlySeek = Assert.Single(diffColBarrier.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.IndexSeek);
        Assert.Equal(codeIdxNum, codeOnlySeek.PhysicalIndexNumber);

        // 5. M-1 (derived non-identity order): `SELECT -Shareholders.HolderId AS NegHolderId FROM Shareholders ORDER BY Shareholders.HolderId`
        //    MUST emit PhysicalOrderProperty.Unordered on DerivedScope and MUST NOT select MergeJoin!
        const string nonIdentityDerivedSql =
            "SELECT D.NegHolderId, H.HoldingId " +
            "FROM (SELECT -Shareholders.HolderId AS NegHolderId FROM Shareholders ORDER BY Shareholders.HolderId) AS D " +
            "INNER JOIN (SELECT HolderId, HoldingId FROM Holdings ORDER BY HolderId) AS H " +
            "ON D.NegHolderId = H.HolderId";
        PhysicalPlan nonIdentPlan = BuildPhysicalPlan(scaledDb, nonIdentityDerivedSql);
        Assert.DoesNotContain(nonIdentPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.MergeJoin);
        PhysicalPlanNode negDerived = Assert.Single(nonIdentPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.DerivedScope && n.SourceName == "D");
        Assert.Equal(PhysicalOrderKind.Unordered, negDerived.DeliveredOrder.Kind);

        // Contrast: identity-projected derived column DOES remap cleanly into outer SourceSlot with OutputColumnIndex = 0!
        PhysicalPlan identPlan = BuildPhysicalPlan(
            scaledDb,
            "SELECT D.HolderId FROM (SELECT HolderId FROM Shareholders ORDER BY HolderId) AS D");
        PhysicalPlanNode identDerived = Assert.Single(identPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.DerivedScope);
        Assert.Equal(PhysicalOrderKind.ExplicitKeys, identDerived.DeliveredOrder.Kind);
        OrderKeyRequirement remappedKey = Assert.Single(identDerived.DeliveredOrder.Keys);
        Assert.Equal(0, remappedKey.SourceSlot);
        Assert.Equal(-1, remappedKey.ColumnPhysicalNumber);
        Assert.Equal(0, remappedKey.OutputColumnIndex);

        // 6. M-2 (DetachForCache strips ValueSyntax and PureExpression from SeekBounds):
        PhysicalPlan paramPlan = BuildPhysicalPlan(scaledDb, "SELECT HoldingId, Shares FROM Holdings WHERE HoldingId = [p]");
        PhysicalPlanNode preDetachSeek = Assert.Single(paramPlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.IndexSeek);
        Assert.NotNull(Assert.Single(preDetachSeek.SeekBounds).ValueSyntax);

        PhysicalPlan detached = paramPlan.DetachForCache();
        Assert.Null(detached.LogicalPlan);
        PhysicalPlanNode postDetachSeek = Assert.Single(detached.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.IndexSeek);
        SargableBoundSpec detachedBound = Assert.Single(postDetachSeek.SeekBounds);
        Assert.Null(detachedBound.ValueSyntax);
        Assert.Null(detachedBound.PureExpression);
        Assert.Equal(SargableBoundKind.ParameterSlot, detachedBound.Kind);
        Assert.Equal(0, detachedBound.ParameterIndex);
        Assert.Equal("p", detachedBound.ParameterName, ignoreCase: true);

        // 7. M-3 (AST-offset positional `?` index resolution):
        //    `SELECT HoldingId, Shares FROM Holdings WHERE HoldingId >= ? AND HoldingId <= ?` -> slots 0 and 1!
        PhysicalPlan posRangePlan = BuildPhysicalPlan(
            scaledDb,
            "SELECT HoldingId, Shares FROM Holdings WHERE HoldingId >= ? AND HoldingId <= ?");
        PhysicalPlanNode posSeek = Assert.Single(posRangePlan.EnumerateNodes(), n => n.Kind == PhysicalOperatorKind.IndexSeek);
        Assert.Equal(2, posSeek.SeekBounds.Length);
        Assert.Contains(posSeek.SeekBounds, b => b.IsParameter && b.Operator == SargableBoundOperator.GreaterThanOrEqual && b.ParameterIndex == 0);
        Assert.Contains(posSeek.SeekBounds, b => b.IsParameter && b.Operator == SargableBoundOperator.LessThanOrEqual && b.ParameterIndex == 1);

        // 8. M-4 (subquery under CreateOnDemand preserves OnDemandSpillOnly = true and keeps LazySqlTempStore unmaterialized):
        int subFactoryCalls = 0;
        SqlExecutionOptions subOnDemand = SqlExecutionOptions.CreateOnDemand(
            budgetBytes: SqlExecutionOptions.DefaultOnDemandBudgetBytes,
            lazyTempStoreFactory: () =>
            {
                subFactoryCalls++;
                return new MemorySqlTempStore();
            });
        using var subLazy = Assert.IsType<LazySqlTempStore>(subOnDemand.TempStore);
        const string subSql =
            "SELECT HolderId, HolderName FROM Shareholders " +
            "WHERE HolderId IN (SELECT HolderId FROM Holdings) ORDER BY HolderId";
        List<string[]> subResident = ExecuteSql(rawDb, subSql, ResultKind.Snapshot, options: null);
        List<string[]> subOnDemandRows = ExecuteSql(rawDb, subSql, ResultKind.Snapshot, options: subOnDemand);
        Assert.NotEmpty(subResident);
        Assert.Equal(subResident.Count, subOnDemandRows.Count);
        for (int i = 0; i < subResident.Count; i++)
        {
            Assert.Equal(subResident[i], subOnDemandRows[i]);
        }
        Assert.Equal(0, subFactoryCalls);
        Assert.False(subLazy.IsMaterialized);

        // 9. m-2 (explicit LazySqlTempStore passed via TempStore stays unmaterialized until overflow and is caller-disposed):
        int initFactoryCalls = 0;
        using var initLazy = new LazySqlTempStore(() =>
        {
            initFactoryCalls++;
            return new MemorySqlTempStore();
        });
        var initOpts = new SqlExecutionOptions
        {
            Budget = new SqlExecutionBudget(SqlExecutionOptions.DefaultOnDemandBudgetBytes),
            TempStore = initLazy,
            OnDemandSpillOnly = true,
        };
        Assert.Same(initLazy, initOpts.TempStore);
        Assert.False(initLazy.IsMaterialized);
        Assert.Equal(0, initFactoryCalls);
    }
}
