using CalcDb.Format;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Specialization;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Work Package W-14 Phase 1 (<c>W-14/logical-ir-and-stats</c>, Book v1.3 <c>RC-66</c>, II-11 §§3, 32–34):
/// verifies <see cref="SemanticContract"/>, <see cref="LogicalPlanBuilder"/>, <see cref="LogicalOptimizer"/>,
/// and zero-mutation <see cref="CatalogStatisticsProvider"/> across all <see cref="BoundSelect"/> shapes.
/// </summary>
public sealed class W14LogicalIrAndStatsTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    private static void ExecOk(WritableSqlFixture db, string sql)
    {
        ActionOutcome res = ActionExecutor.Execute(sql, db, options: 128);
        Assert.True(res.Succeeded, $"SQL failed: {sql}\n{res.Failure}");
    }

    private static WritableSqlFixture CreatePlannerFixture()
    {
        var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Orders (OrderId LONG CONSTRAINT PK_Orders PRIMARY KEY, CustId LONG, Amount CURRENCY, Price DOUBLE, Tag TEXT(30), Notes MEMO, Created DATETIME, Active BIT)");
        ExecOk(db, "CREATE INDEX IX_Orders_Cust ON Orders (CustId)");
        ExecOk(db, "CREATE INDEX IX_Orders_CustOrd ON Orders (CustId, OrderId)");
        ExecOk(db, "CREATE INDEX IX_Orders_Tag ON Orders (Tag)");
        ExecOk(db, "CREATE INDEX IX_Orders_IgnNull ON Orders (CustId) WITH IGNORE NULL");

        ExecOk(db, "CREATE TABLE Customers (CustId LONG CONSTRAINT PK_Cust PRIMARY KEY, Name TEXT(40), Tier LONG, Region TEXT(20))");
        ExecOk(db, "CREATE INDEX IX_Cust_Tier ON Customers (Tier)");

        ExecOk(db, "CREATE TABLE Products (ProdId LONG CONSTRAINT PK_Prod PRIMARY KEY, Label TEXT(30), CategoryId LONG)");

        for (int i = 1; i <= 10; i++)
        {
            ExecOk(db, $"INSERT INTO Customers VALUES ({i}, 'Cust{i}', {i % 3}, 'R{i % 2}')");
            ExecOk(db, $"INSERT INTO Products VALUES ({i}, 'Prod{i}', {i % 4})");
        }
        for (int i = 1; i <= 25; i++)
        {
            ExecOk(db, $"INSERT INTO Orders VALUES ({i}, {(i % 10) + 1}, {i * 10}, {i * 1.5}, 'T{i % 5}', 'Memo{i}', #2026-01-{(i % 28) + 1:00}#, {(i % 2 == 0 ? "True" : "False")})");
        }
        db.OnSchemaPublished(db.PageCount);
        return db;
    }

    [Fact]
    public void Shadow_plan_lowers_and_optimizes_all_bound_select_shapes_deterministically()
    {
        using WritableSqlFixture db = CreatePlannerFixture();
        string[] queries =
        [
            "SELECT 1 + 2 AS Three",
            "SELECT OrderId, CustId FROM Orders",
            "SELECT OrderId, Amount FROM Orders WHERE CustId = 3 AND Amount > 50 ORDER BY Amount DESC",
            "SELECT TOP 5 OrderId, Amount FROM Orders ORDER BY Amount DESC",
            "SELECT TOP 20 PERCENT OrderId, Amount FROM Orders ORDER BY Amount ASC",
            "SELECT DISTINCT Tier FROM Customers",
            "SELECT DISTINCTROW Orders.OrderId, Orders.CustId FROM Orders INNER JOIN Customers ON Orders.CustId = Customers.CustId",
            "SELECT CustId, Count(*) AS Cnt, Sum(Amount) AS Tot FROM Orders GROUP BY CustId HAVING Count(*) > 1 ORDER BY CustId",
            "SELECT CustId, First(Tag) AS FirstTag, Sum(Price) AS FloatSum FROM Orders GROUP BY CustId",
            "SELECT Orders.OrderId, Customers.Name FROM Orders INNER JOIN Customers ON Orders.CustId = Customers.CustId WHERE Customers.Tier = 1",
            "SELECT Customers.CustId, Orders.OrderId FROM Customers LEFT JOIN Orders ON Customers.CustId = Orders.CustId WHERE Orders.Amount > 100",
            "SELECT Customers.CustId, Orders.OrderId FROM Customers RIGHT JOIN Orders ON Customers.CustId = Orders.CustId",
            "SELECT Orders.OrderId, Customers.Name, Products.Label FROM (Orders INNER JOIN Customers ON Orders.CustId = Customers.CustId) INNER JOIN Products ON Orders.OrderId = Products.ProdId",
            "SELECT Orders.OrderId, Customers.CustId FROM Orders, Customers WHERE Orders.CustId = Customers.CustId",
            "SELECT D.OrderId FROM (SELECT OrderId, CustId FROM Orders) AS D WHERE D.CustId = 2",
            "SELECT CustId FROM Customers UNION SELECT CustId FROM Orders ORDER BY CustId",
            "SELECT CustId FROM Customers UNION ALL SELECT CustId FROM Orders",
            "SELECT CustId FROM Customers WHERE EXISTS (SELECT 1 FROM Orders WHERE Orders.CustId = Customers.CustId)",
            "SELECT CustId FROM Customers WHERE NOT EXISTS (SELECT 1 FROM Orders WHERE Orders.CustId = Customers.CustId)",
            "SELECT CustId FROM Customers WHERE CustId IN (SELECT CustId FROM Orders)",
            "SELECT CustId FROM Customers WHERE CustId NOT IN (SELECT CustId FROM Orders)",
            "SELECT CustId, (SELECT Count(*) FROM Orders WHERE Orders.CustId = Customers.CustId) AS OrdCnt FROM Customers",
            "TRANSFORM Sum(Amount) SELECT CustId FROM Orders GROUP BY CustId PIVOT Tag",
            "TRANSFORM Count(OrderId) SELECT CustId FROM Orders GROUP BY CustId PIVOT Tag IN ('T0', 'T1', 'T2')",
        ];

        foreach (string sql in queries)
        {
            using BoundSelect? bound = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
            Assert.True(bound is not null && bindFail is null, $"Failed to bind: {sql}\n{bindFail}");

            foreach (ResultKind kind in new[] { ResultKind.Snapshot, ResultKind.Dynaset, ResultKind.ForwardOnly })
            {
                LogicalPlan lowered = LogicalPlanBuilder.Build(bound!, db, kind);
                string formatted1 = lowered.FormatPlan();
                string formatted2 = LogicalPlanBuilder.Build(bound!, db, kind).FormatPlan();
                Assert.False(string.IsNullOrWhiteSpace(formatted1));
                Assert.Equal(formatted1, formatted2);

                OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(lowered);
                Assert.True(opt.Converged, $"Optimizer did not converge for: {sql}");
                Assert.False(string.IsNullOrWhiteSpace(opt.Plan.FormatPlan()));
            }
        }
    }

    [Fact]
    public void SemanticContract_classifies_order_effect_provenance_and_null_safety()
    {
        using WritableSqlFixture db = CreatePlannerFixture();

        // 1. OrderRequirement & ProvenanceRequirement: Dynaset unfiltered PK vs Snapshot vs ORDER BY vs TOP WITH TIES
        using (BoundSelect? b1 = BoundSelect.Prepare("SELECT OrderId, CustId FROM Orders", db, out _))
        {
            SemanticContract dynContract = SemanticContractClassifier.ClassifySelect(b1!, ResultKind.Dynaset);
            Assert.Equal(OrderRequirementKind.ExactIndexOrder, dynContract.Order.Kind);
            Assert.True(dynContract.Provenance.RequiresBaseRowIds);
            Assert.False(dynContract.AllowsCoveringIndexScan);

            SemanticContract snapContract = SemanticContractClassifier.ClassifySelect(b1!, ResultKind.Snapshot);
            Assert.Equal(OrderRequirementKind.ExactStorageOrder, snapContract.Order.Kind);
            Assert.False(snapContract.Provenance.RequiresBaseRowIds);
            Assert.True(snapContract.AllowsCoveringIndexScan);
        }

        // 2. TOP N ORDER BY preserves TopWithTies = true
        using (BoundSelect? bTop = BoundSelect.Prepare("SELECT TOP 3 OrderId, Amount FROM Orders ORDER BY Amount DESC", db, out _))
        {
            SemanticContract cTop = SemanticContractClassifier.ClassifySelect(bTop!, ResultKind.Snapshot);
            Assert.Equal(OrderRequirementKind.ExplicitOrderBy, cTop.Order.Kind);
            Assert.True(cTop.Order.TopWithTies);
            Assert.Single(cTop.Order.OrderKeys);
            Assert.True(cTop.Order.OrderKeys[0].Descending);
        }

        // 3. Order-sensitive aggregates (First, Last, Sum(Double) per F-115) block order-changing rewrites; Count/Sum(Currency) allow them
        using (BoundSelect? bFloat = BoundSelect.Prepare("SELECT CustId, Sum(Price) FROM Orders GROUP BY CustId", db, out _))
        {
            SemanticContract cFloat = SemanticContractClassifier.ClassifySelect(bFloat!, ResultKind.Snapshot);
            Assert.True(cFloat.Order.HasOrderSensitiveAggregate);
            Assert.False(cFloat.Order.AllowsOrderChangingRewrites);
        }
        using (BoundSelect? bFirst = BoundSelect.Prepare("SELECT CustId, First(Tag) FROM Orders GROUP BY CustId", db, out _))
        {
            SemanticContract cFirst = SemanticContractClassifier.ClassifySelect(bFirst!, ResultKind.Snapshot);
            Assert.True(cFirst.Order.HasOrderSensitiveAggregate);
            Assert.False(cFirst.Order.AllowsOrderChangingRewrites);
        }
        using (BoundSelect? bCount = BoundSelect.Prepare("SELECT CustId, Count(*), Sum(Amount) FROM Orders GROUP BY CustId", db, out _))
        {
            SemanticContract cCount = SemanticContractClassifier.ClassifySelect(bCount!, ResultKind.Snapshot);
            Assert.False(cCount.Order.HasOrderSensitiveAggregate);
            Assert.True(cCount.Order.AllowsOrderChangingRewrites);
            Assert.False(cCount.Provenance.RequiresBaseRowIds);
        }

        // 4. EffectClass: PureTotal vs PureFallible vs Volatile vs HostCallback
        using (BoundSelect? bPure = BoundSelect.Prepare("SELECT OrderId FROM Orders WHERE CustId = 3 AND Active = True", db, out _))
        {
            Assert.Equal(EffectClass.PureTotal, SemanticContractClassifier.ClassifySelect(bPure!, ResultKind.Snapshot).Effect);
        }
        using (BoundSelect? bFallible = BoundSelect.Prepare("SELECT OrderId FROM Orders WHERE 1 / CustId > 0", db, out _))
        {
            Assert.Equal(EffectClass.PureFallible, SemanticContractClassifier.ClassifySelect(bFallible!, ResultKind.Snapshot).Effect);
        }
        using (BoundSelect? bVolatile = BoundSelect.Prepare("SELECT OrderId, Rnd() FROM Orders", db, out _))
        {
            Assert.Equal(EffectClass.Volatile, SemanticContractClassifier.ClassifySelect(bVolatile!, ResultKind.Snapshot).Effect);
        }
        using (BoundSelect? bDomain = BoundSelect.Prepare("SELECT OrderId FROM Orders WHERE DCount('*', 'Customers') > 0", db, out _))
        {
            Assert.Equal(EffectClass.HostCallback, SemanticContractClassifier.ClassifySelect(bDomain!, ResultKind.Snapshot).Effect);
        }
    }

    [Fact]
    public void NullSafety_distinguishes_null_rejecting_from_non_rejecting_predicates()
    {
        using WritableSqlFixture db = CreatePlannerFixture();

        // Null-rejecting predicates on Orders (slot 1 in Customers LEFT JOIN Orders):
        string[] rejecting =
        [
            "SELECT Customers.CustId FROM Customers LEFT JOIN Orders ON Customers.CustId = Orders.CustId WHERE Orders.Amount > 10",
            "SELECT Customers.CustId FROM Customers LEFT JOIN Orders ON Customers.CustId = Orders.CustId WHERE Orders.OrderId IS NOT NULL",
            "SELECT Customers.CustId FROM Customers LEFT JOIN Orders ON Customers.CustId = Orders.CustId WHERE NOT IsNull(Orders.OrderId)",
            "SELECT Customers.CustId FROM Customers LEFT JOIN Orders ON Customers.CustId = Orders.CustId WHERE Orders.Tag LIKE 'T*'",
            "SELECT Customers.CustId FROM Customers LEFT JOIN Orders ON Customers.CustId = Orders.CustId WHERE Orders.Amount BETWEEN 10 AND 50",
            "SELECT Customers.CustId FROM Customers LEFT JOIN Orders ON Customers.CustId = Orders.CustId WHERE Orders.CustId IN (1, 2, 3)",
        ];
        foreach (string sql in rejecting)
        {
            using BoundSelect? b = BoundSelect.Prepare(sql, db, out SqlFailure? f);
            Assert.Null(f);
            Assert.True(NullSafety.IsNullRejecting(b!.Syntax.Where!.Syntax.Root, 1, b.Sources), $"Expected null-rejecting: {sql}");
        }

        // Non-null-rejecting predicates on Orders (slot 1): MUST NOT prove null-rejecting!
        string[] nonRejecting =
        [
            "SELECT Customers.CustId FROM Customers LEFT JOIN Orders ON Customers.CustId = Orders.CustId WHERE Orders.OrderId IS NULL",
            "SELECT Customers.CustId FROM Customers LEFT JOIN Orders ON Customers.CustId = Orders.CustId WHERE IIf(IsNull(Orders.OrderId), 1, 0) = 1",
            "SELECT Customers.CustId FROM Customers LEFT JOIN Orders ON Customers.CustId = Orders.CustId WHERE (Orders.Tag & 'x') = 'x'",
            "SELECT Customers.CustId FROM Customers LEFT JOIN Orders ON Customers.CustId = Orders.CustId WHERE Orders.Amount > 10 OR Customers.Tier = 1",
        ];
        foreach (string sql in nonRejecting)
        {
            using BoundSelect? b = BoundSelect.Prepare(sql, db, out SqlFailure? f);
            Assert.Null(f);
            Assert.False(NullSafety.IsNullRejecting(b!.Syntax.Where!.Syntax.Root, 1, b.Sources), $"Must NOT be null-rejecting: {sql}");
        }

        // Also verify Nz(...) directly via ExpressionSyntax.Parse (Nz is an Access host function, not standalone Jet SQL).
        using (BoundSelect? baseJoin = BoundSelect.Prepare("SELECT Customers.CustId FROM Customers LEFT JOIN Orders ON Customers.CustId = Orders.CustId", db, out _))
        using (CalcDb.Expressions.ExpressionSyntax nzSyntax = CalcDb.Expressions.ExpressionSyntax.Parse("Nz(Orders.Amount, 0) = 0"))
        {
            Assert.NotNull(nzSyntax.Root);
            Assert.False(NullSafety.IsNullRejecting(nzSyntax.Root, 1, baseJoin!.Sources));
        }
    }

    [Fact]
    public void Optimizer_folds_pure_total_constants_and_pins_fallible_constants()
    {
        using WritableSqlFixture db = CreatePlannerFixture();

        // PureTotal tautology `1 = 1` is folded away.
        using (BoundSelect? b = BoundSelect.Prepare("SELECT OrderId FROM Orders WHERE 1 = 1 AND CustId = 5", db, out _))
        {
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db));
            LogicalScan scan = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalScan>());
            Assert.Single(scan.PushedPredicates);
            Assert.DoesNotContain(scan.PushedPredicates, p => p.ExpressionText.Contains("1 = 1"));
        }

        // PureTotal contradiction `1 = 0` marks ConstantTruthValue == false.
        using (BoundSelect? b = BoundSelect.Prepare("SELECT OrderId FROM Orders WHERE 1 = 0", db, out _))
        {
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db));
            LogicalScan scan = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalScan>());
            Assert.Contains(scan.PushedPredicates, p => p.IsAlwaysFalse);
        }

        // PureFallible `1 / 0 = 1` MUST NOT be folded away or pushed into scan!
        using (BoundSelect? b = BoundSelect.Prepare("SELECT OrderId FROM Orders WHERE 1 / 0 = 1", db, out _))
        {
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db));
            LogicalFilter filter = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalFilter>());
            Assert.Equal(EffectClass.PureFallible, filter.Predicates[0].Effect);
            Assert.Null(filter.Predicates[0].ConstantTruthValue);
        }
    }

    [Fact]
    public void Optimizer_equivalence_classes_and_outer_to_inner_reduction_and_filter_pushdown()
    {
        using WritableSqlFixture db = CreatePlannerFixture();

        // 1. Equivalence class: `Orders.CustId = Customers.CustId AND Customers.CustId = 5` derives `Orders.CustId = 5` and pushes to both scans!
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT Orders.OrderId, Customers.Name FROM Orders INNER JOIN Customers ON Orders.CustId = Customers.CustId WHERE Customers.CustId = 5",
            db,
            out _))
        {
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db));
            LogicalScan[] scans = opt.Plan.EnumerateNodes().OfType<LogicalScan>().ToArray();
            Assert.Equal(2, scans.Length);
            LogicalScan ordersScan = scans.Single(s => s.TableName == "Orders");
            LogicalScan custScan = scans.Single(s => s.TableName == "Customers");
            Assert.Contains(custScan.PushedPredicates, p => p.ExpressionText.Contains("CustId = 5"));
            Assert.Contains(ordersScan.PushedPredicates, p => p.IsSynthesized && p.ExpressionText.Contains("CustId = 5"));
        }

        // 2. Outer-to-inner join reduction: LEFT JOIN with `WHERE Orders.Amount > 50` reduces to INNER JOIN and pushes predicate to Orders scan!
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT Customers.CustId, Orders.OrderId FROM Customers LEFT JOIN Orders ON Customers.CustId = Orders.CustId WHERE Orders.Amount > 50",
            db,
            out _))
        {
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db));
            LogicalJoin join = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalJoin>());
            Assert.Equal(LogicalJoinKind.Inner, join.Kind);
            Assert.True(join.ReducedFromOuter);
            Assert.Contains(opt.RewriteDecisions, d => d.RuleId == RewriteRuleId.PushFilterBelowOuterJoinOrReduce && d.Admitted);
        }

        // 3. LEFT JOIN with `WHERE Orders.OrderId IS NULL` MUST STAY LEFT JOIN (T-SQL-22)!
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT Customers.CustId FROM Customers LEFT JOIN Orders ON Customers.CustId = Orders.CustId WHERE Orders.OrderId IS NULL",
            db,
            out _))
        {
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db));
            LogicalJoin join = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalJoin>());
            Assert.Equal(LogicalJoinKind.Left, join.Kind);
            Assert.False(join.ReducedFromOuter);
            Assert.Contains(opt.RewriteDecisions, d => d.RuleId == RewriteRuleId.PushFilterBelowOuterJoinOrReduce && !d.Admitted && d.IneligibilityReason == RewriteIneligibilityReason.UnprovedNullOrRowCoverage);
        }

        // 4. Filter pushdown into derived table
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT D.OrderId FROM (SELECT OrderId, CustId FROM Orders) AS D WHERE D.CustId = 7",
            db,
            out _))
        {
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db));
            LogicalScan innerScan = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalScan>());
            Assert.Contains(innerScan.PushedPredicates, p => p.ExpressionText.Contains("CustId = 7"));
        }

        // 5. PureFallible filter stays pinned above INNER JOIN
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT Orders.OrderId FROM Orders INNER JOIN Customers ON Orders.CustId = Customers.CustId WHERE 1 / Orders.CustId > 0",
            db,
            out _))
        {
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db));
            LogicalFilter filter = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalFilter>());
            Assert.IsType<LogicalJoin>(filter.Child);
            Assert.Contains(opt.RewriteDecisions, d => d.RuleId == RewriteRuleId.PushFilterBelowInnerJoin && !d.Admitted && d.IneligibilityReason == RewriteIneligibilityReason.EffectfulDemand);
        }
    }

    [Fact]
    public void Optimizer_unnests_subqueries_with_3vl_not_in_and_effect_guards()
    {
        using WritableSqlFixture db = CreatePlannerFixture();
        // C-1: subquery unnesting is gated off by default until full M1 predicate extraction + Op.Subquery substitution lands;
        // this test explicitly opts in to verify the v1.3.0 unnesting/3VL/effect guard logic.
        var unnestOpts = new LogicalOptimizerOptions(EnableSubqueryUnnesting: true);

        // EXISTS -> Semi
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT CustId FROM Customers WHERE EXISTS (SELECT 1 FROM Orders WHERE Orders.CustId = Customers.CustId)",
            db,
            out _))
        {
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db), unnestOpts);
            LogicalJoin join = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalJoin>());
            Assert.Equal(LogicalJoinKind.Semi, join.Kind);
        }

        // NOT EXISTS -> Anti (non-null-aware)
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT CustId FROM Customers WHERE NOT EXISTS (SELECT 1 FROM Orders WHERE Orders.CustId = Customers.CustId)",
            db,
            out _))
        {
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db), unnestOpts);
            LogicalJoin join = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalJoin>());
            Assert.Equal(LogicalJoinKind.Anti, join.Kind);
            Assert.False(join.NullAwareAnti);
        }

        // NOT IN nullable column -> Anti WITH NullAwareAnti = true and InnerKeyProvablyNotNull = false (T-SQL-28!)
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT CustId FROM Customers WHERE CustId NOT IN (SELECT CustId FROM Orders)",
            db,
            out _))
        {
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db), unnestOpts);
            LogicalJoin join = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalJoin>());
            Assert.Equal(LogicalJoinKind.Anti, join.Kind);
            Assert.True(join.NullAwareAnti);
            Assert.False(join.InnerKeyProvablyNotNull);
        }

        // NOT IN Primary Key column -> Anti WITH NullAwareAnti = true and InnerKeyProvablyNotNull = true
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT CustId FROM Orders WHERE CustId NOT IN (SELECT CustId FROM Customers)",
            db,
            out _))
        {
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db), unnestOpts);
            LogicalJoin join = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalJoin>());
            Assert.Equal(LogicalJoinKind.Anti, join.Kind);
            Assert.True(join.NullAwareAnti);
            Assert.True(join.InnerKeyProvablyNotNull);
        }

        // Correlated scalar aggregate subquery -> Left join
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT CustId, (SELECT Count(*) FROM Orders WHERE Orders.CustId = Customers.CustId) AS Cnt FROM Customers",
            db,
            out _))
        {
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db), unnestOpts);
            LogicalJoin join = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalJoin>());
            Assert.Equal(LogicalJoinKind.Left, join.Kind);
        }

        // Fallible subquery MUST NOT be unnested
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT CustId FROM Customers WHERE EXISTS (SELECT 1 FROM Orders WHERE Orders.CustId = Customers.CustId AND 1 / Orders.Amount > 0)",
            db,
            out _))
        {
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db), unnestOpts);
            Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalSubqueryApply>());
            Assert.Contains(opt.RewriteDecisions, d => d.RuleId == RewriteRuleId.DecorrelateOrMemoizeNestedQuery && !d.Admitted && d.IneligibilityReason == RewriteIneligibilityReason.EffectfulDemand);
        }
    }

    [Fact]
    public void CatalogStatisticsProvider_enforces_zero_mutation_covering_lossiness_ignore_nulls_and_invalidation()
    {
        using WritableSqlFixture db = CreatePlannerFixture();
        TableDefinition orders = db.Table("Orders")!;

        var provider = new CatalogStatisticsProvider("fixture-orders");
        TableStatistics stats = provider.GetTableStatistics("Orders", orders);

        // Zero-mutation advisory guarantees (II-11 §33)
        Assert.False(stats.ProvesUniqueness);
        Assert.False(stats.IsAuthoritativeScanBound);
        Assert.False(stats.InvokedUserExpressions);
        Assert.False(stats.WrotePrivateCatalogBytes);
        Assert.Equal(25, stats.RowCount);
        Assert.True(stats.EstimatedAverageRowBytes >= 16);
        Assert.True(stats.EstimatedDataPages >= 1.0);
        Assert.Equal(1, provider.CachedEntryCount);

        // Lossless covering check: CustId/OrderId fixed keys are lossless, Text Tag index is LOSSY!
        IndexStatistics custOrdIdx = stats.Indexes.Single(i => i.LogicalName.Equals("IX_Orders_CustOrd", StringComparison.OrdinalIgnoreCase));
        Assert.True(custOrdIdx.IsAllColumnsLosslessCovering);
        Assert.True(custOrdIdx.IsCompleteForTableScan);

        IndexStatistics tagIdx = stats.Indexes.Single(i => i.LogicalName.Equals("IX_Orders_Tag", StringComparison.OrdinalIgnoreCase));
        Assert.False(tagIdx.IsAllColumnsLosslessCovering);

        // IgnoreNulls index MUST report IsCompleteForTableScan == false!
        IndexStatistics ignNullIdx = stats.Indexes.Single(i => i.LogicalName.Equals("IX_Orders_IgnNull", StringComparison.OrdinalIgnoreCase));
        Assert.True(ignNullIdx.IgnoreNulls);
        Assert.False(ignNullIdx.IsCompleteForTableScan);

        // Schema invalidation bumps generation and clears cache
        long genBefore = provider.SchemaGeneration;
        long genAfter = provider.InvalidateSchema();
        Assert.Equal(genBefore + 1, genAfter);
        Assert.Equal(0, provider.CachedEntryCount);

        // DisposableTableStatistics interoperability
        DisposableTableStatistics disp = stats.ToDisposableTableStatistics();
        Assert.Equal("Orders", disp.TableName);
        Assert.Equal(25, disp.EstimatedRowCount);
        Assert.False(disp.ProvesUniqueness);

        // Selectivity & join cardinality monotonicity
        double innerCard = provider.EstimateJoinCardinality(LogicalJoinKind.Inner, 1000, 100, leftKeyNdv: 100, rightKeyNdv: 100);
        double crossCard = provider.EstimateJoinCardinality(LogicalJoinKind.Cross, 1000, 100);
        double leftCard = provider.EstimateJoinCardinality(LogicalJoinKind.Left, 1000, 100, leftKeyNdv: 100, rightKeyNdv: 100);
        Assert.True(innerCard < crossCard);
        Assert.True(leftCard >= 1000.0);
    }

    [Fact]
    public void Gate4_regression_guards_for_self_join_subquery_scope_fallible_order_and_null_safety()
    {
        using WritableSqlFixture db = CreatePlannerFixture();

        // 1. Self-join ScopeName strict resolution: `Orders AS O1 RIGHT JOIN Orders ... WHERE Orders.Amount > 10`
        // Slot 0 is O1 (nullable), Slot 1 is Orders (preserved). Must NOT reduce RIGHT -> INNER!
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT O1.OrderId, Orders.OrderId FROM Orders AS O1 RIGHT JOIN Orders ON O1.OrderId = Orders.CustId WHERE Orders.Amount > 10",
            db,
            out SqlFailure? f))
        {
            Assert.Null(f);
            Assert.False(NullSafety.IsNullRejecting(b!.Syntax.Where!.Syntax.Root, 0, b.Sources));
            Assert.True(NullSafety.IsNullRejecting(b.Syntax.Where.Syntax.Root, 1, b.Sources));
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b, db));
            LogicalJoin join = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalJoin>());
            Assert.Equal(LogicalJoinKind.Right, join.Kind);
            Assert.False(join.ReducedFromOuter);
        }

        // C-1: subquery unnesting is gated off by default; opt in explicitly to verify Gate 4 unnesting guards (items 2–4, 9).
        var unnestOpts = new LogicalOptimizerOptions(EnableSubqueryUnnesting: true);

        // 2. Disjunction `WHERE EXISTS(...) OR Customers.Tier = 1` MUST stay LogicalSubqueryApply (not Semi join)!
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT CustId FROM Customers WHERE EXISTS (SELECT 1 FROM Orders WHERE Orders.CustId = Customers.CustId) OR Customers.Tier = 1",
            db,
            out SqlFailure? f))
        {
            Assert.Null(f);
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db), unnestOpts);
            Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalSubqueryApply>());
            Assert.Empty(opt.Plan.EnumerateNodes().OfType<LogicalJoin>());
        }

        // 3. `WHERE NOT (CustId IN (SELECT ...))` MUST unnest to 3VL Null-Aware Anti (NEVER positive Semi)!
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT CustId FROM Customers WHERE NOT (CustId IN (SELECT CustId FROM Orders))",
            db,
            out SqlFailure? f))
        {
            Assert.Null(f);
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db), unnestOpts);
            LogicalJoin join = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalJoin>());
            Assert.Equal(LogicalJoinKind.Anti, join.Kind);
            Assert.True(join.NullAwareAnti);
        }

        // 4. Correlated scalar Count(*) subquery with outer WHERE stays Left join with CoalesceCountToZero and isolated slots!
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT CustId, (SELECT Count(*) FROM Orders WHERE Orders.CustId = Customers.CustId) AS Cnt FROM Customers WHERE Customers.Tier = 1",
            db,
            out SqlFailure? f))
        {
            Assert.Null(f);
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db), unnestOpts);
            LogicalJoin join = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalJoin>());
            Assert.Equal(LogicalJoinKind.Left, join.Kind);
            Assert.True(join.IsSubqueryJoin);
            Assert.True(join.CoalesceCountToZero);
            Assert.False(join.ReducedFromOuter);
            LogicalScan custScan = opt.Plan.EnumerateNodes().OfType<LogicalScan>().Single(s => s.TableName == "Customers");
            Assert.All(custScan.RequiredColumnOrdinals, ord => Assert.InRange(ord, 0, custScan.Table.Columns.Count - 1));
        }

        // 5. Throw-on-Null functions (`CInt`, `Sqr`) MUST NOT be classified as NullRejecting!
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT Customers.CustId FROM Customers LEFT JOIN Orders ON Customers.CustId = Orders.CustId WHERE CInt(Orders.Amount) > 0",
            db,
            out SqlFailure? f))
        {
            Assert.Null(f);
            Assert.False(NullSafety.IsNullRejecting(b!.Syntax.Where!.Syntax.Root, 1, b.Sources));
        }

        // 6. Error evaluation order (`r-par-1/err-where-evaluation-order`): `WHERE 1 / CustId > 0 AND Amount > 100`
        // MUST NOT push `Amount > 100` past the earlier fallible `1 / CustId > 0`!
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT OrderId FROM Orders WHERE 1 / CustId > 0 AND Amount > 100",
            db,
            out SqlFailure? f))
        {
            Assert.Null(f);
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db));
            LogicalScan scan = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalScan>());
            Assert.Empty(scan.PushedPredicates);
            LogicalFilter filter = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalFilter>());
            Assert.Equal(2, filter.Predicates.Length);
        }

        // 7. ORDER BY fallible expression propagates to RootContract.Effect!
        using (BoundSelect? b = BoundSelect.Prepare("SELECT OrderId FROM Orders ORDER BY 1 / CustId", db, out SqlFailure? f))
        {
            Assert.Null(f);
            LogicalPlan plan = LogicalPlanBuilder.Build(b!, db);
            Assert.Equal(EffectClass.PureFallible, plan.RootContract.Effect);
        }

        // 8. Order-sensitive aggregate (`First`) blocks join reordering on child LogicalJoin!
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT Customers.CustId, First(Orders.Tag) FROM Customers INNER JOIN Orders ON Customers.CustId = Orders.CustId GROUP BY Customers.CustId",
            db,
            out SqlFailure? f))
        {
            Assert.Null(f);
            LogicalPlan plan = LogicalPlanBuilder.Build(b!, db);
            LogicalJoin join = Assert.Single(plan.EnumerateNodes().OfType<LogicalJoin>());
            Assert.False(join.Contract.CanReorderJoins);
        }

        // 9. Qualified + multi-conjunct `IS NOT NULL` proves InnerKeyProvablyNotNull for NOT IN, and Dynaset PK range uses ExactIndexOrder!
        using (BoundSelect? b = BoundSelect.Prepare(
            "SELECT CustId FROM Customers WHERE CustId NOT IN (SELECT CustId FROM Orders WHERE Orders.CustId IS NOT NULL AND Amount > 0)",
            db,
            out SqlFailure? f))
        {
            Assert.Null(f);
            OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(b!, db), unnestOpts);
            LogicalJoin join = Assert.Single(opt.Plan.EnumerateNodes().OfType<LogicalJoin>());
            Assert.Equal(LogicalJoinKind.Anti, join.Kind);
            Assert.True(join.NullAwareAnti);
            Assert.True(join.InnerKeyProvablyNotNull);
        }
        using (BoundSelect? b = BoundSelect.Prepare("SELECT OrderId, CustId FROM Orders WHERE OrderId >= 5", db, out SqlFailure? f))
        {
            Assert.Null(f);
            SemanticContract dynContract = SemanticContractClassifier.ClassifySelect(b!, ResultKind.Dynaset);
            Assert.Equal(OrderRequirementKind.ExactIndexOrder, dynContract.Order.Kind);
        }
    }
}
