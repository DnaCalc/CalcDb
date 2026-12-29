using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Sql.Planning;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Specialization;

/// <summary>Qualified native index range selected by Figure F-116 Rule 1 (II-11 §34).</summary>
public sealed record IndexRangeSpec(
    PhysicalIndex PhysicalIndex,
    ColumnDescriptor Column,
    long? LowerBound,
    bool LowerExclusive,
    long? UpperBound,
    bool UpperExclusive,
    bool RetainResidualPredicate);

/// <summary>Qualified native index traversal satisfying ORDER BY selected by Figure F-116 Rule 2 (II-11 §34).</summary>
public sealed record SortOmissionSpec(
    PhysicalIndex PhysicalIndex,
    ColumnDescriptor Column,
    bool ReverseTraversal);

/// <summary>
/// Options controlling measured specialization planning and execution (II-11 §§31–34, T-SQL-78..83).
/// Every specialization is opt-in and preserves exact serial semantics; ineligible or unbeneficial candidates
/// fall back to the serial path with their exact reason recorded in <see cref="InstalledPlanDiagnostic"/>.
/// </summary>
public sealed class SqlSpecializationOptions
{
    public WorkloadFamily WorkloadFamily { get; init; } = WorkloadFamily.BulkSqlResidentOrSpilled;
    public bool EnableIndexRange { get; init; } = true;
    public bool EnableSortOmission { get; init; } = true;
    public bool EnableFilterPushdown { get; init; } = true;
    public bool EnableExpressionPruning { get; init; } = true;
    public bool EnableJoinReorder { get; init; } = true;
    public bool EnableSubqueryDecorrelation { get; init; } = true;
    public bool EnableSpillableHash { get; init; } = true;
    public bool EnableWorkerPreparation { get; init; } = true;

    public bool IsSingleRowMoveNext { get; init; }
    public bool RequiresUpdateProvenance { get; init; }
    public bool HasDynamicSchemaOrReentryRisk { get; init; }
    public bool HasNonSpillableValues { get; init; }
    public bool AllowOuterJoinReductionProof { get; init; }
    public bool AllowDecorrelationProof { get; init; }
    public bool HasEffectfulOrThrowingPredicate { get; init; }
    public bool HasUncertainEqualityHashRelation { get; init; }
    public bool AllowInnerJoinReorderProof { get; init; }
    public bool AllowPruneUnusedExpressionCandidate { get; init; }

    /// <summary>
    /// Test/fault-injection switch forcing a qualified index seek to fall back to a full scan at runtime,
    /// verifying T-SQL-82 (<see cref="InstalledPlanDiagnostic.ExecutedIndexSeek"/> must report false).
    /// </summary>
    public bool ForceIndexSeekRuntimeFallback { get; init; }

    public int MaxOutOfOrderItems { get; init; } = 4;
    public long MaxOutOfOrderBytes { get; init; } = 256 * 1024;
    public int WorkerIntervalRows { get; init; } = 64;
    public long PlanGeneration { get; init; } = 1;

    public DisposableTableStatistics? TableStatistics { get; init; }
    public StatisticsIncarnationKey? CurrentIncarnation { get; init; }
    public SqlCostModel? CostModel { get; init; }
    public CalibratedUnitCosts? UnitCosts { get; init; }
    public MeasuredSpecializationGate? AdmissionGate { get; init; }
    public AaNoiseControlResult? AaNoiseControl { get; init; }
    public CalcDb.Sql.Spill.SqlExecutionOptions? ExecutionOptions { get; init; }
}

/// <summary>
/// Immutable installed plan produced by <see cref="SqlSpecializationPlanner.Install"/> (II-11 §§32–34).
/// Shared across executions; each execution creates its own <see cref="PlanExecutionTracker"/>.
/// </summary>
public sealed class SpecializedPlanInstallation
{
    internal SpecializedPlanInstallation(
        BoundSelect bound,
        InstalledPlanTemplate template,
        WorkloadFamily workloadFamily,
        IndexRangeSpec? indexRange,
        SortOmissionSpec? sortOmission,
        bool useWorkerPreparation,
        bool useSpillableHash,
        bool usePureDecodeIntoSerialAggregate,
        SpecializationGateDecision? workerGateDecision,
        SqlCostBreakdown serialCostEstimate,
        SqlCostBreakdown selectedCostEstimate,
        int scanOperatorId,
        int? sortOperatorId,
        int? distinctOrAggregateOperatorId,
        int? workerOperatorId,
        int? topOperatorId,
        int projectOperatorId,
        PhysicalPlan? unifiedPhysicalPlan = null)
    {
        Bound = bound;
        Template = template;
        WorkloadFamily = workloadFamily;
        IndexRange = indexRange;
        SortOmission = sortOmission;
        UseWorkerPreparation = useWorkerPreparation;
        UseSpillableHash = useSpillableHash;
        UsePureDecodeIntoSerialAggregate = usePureDecodeIntoSerialAggregate;
        WorkerGateDecision = workerGateDecision;
        SerialCostEstimate = serialCostEstimate;
        SelectedCostEstimate = selectedCostEstimate;
        ScanOperatorId = scanOperatorId;
        SortOperatorId = sortOperatorId;
        DistinctOrAggregateOperatorId = distinctOrAggregateOperatorId;
        WorkerOperatorId = workerOperatorId;
        TopOperatorId = topOperatorId;
        ProjectOperatorId = projectOperatorId;
        UnifiedPhysicalPlan = unifiedPhysicalPlan;
    }

    public BoundSelect Bound { get; }
    public InstalledPlanTemplate Template { get; }
    public WorkloadFamily WorkloadFamily { get; }
    public IndexRangeSpec? IndexRange { get; }
    public SortOmissionSpec? SortOmission { get; }
    public bool UseWorkerPreparation { get; }
    public bool UseSpillableHash { get; }
    public bool UsePureDecodeIntoSerialAggregate { get; }
    public SpecializationGateDecision? WorkerGateDecision { get; }
    public SqlCostBreakdown SerialCostEstimate { get; }
    public SqlCostBreakdown SelectedCostEstimate { get; }

    /// <summary>
    /// The unified W-14 cost-based <see cref="PhysicalPlan"/> compiled for this query through
    /// <see cref="LogicalPlanBuilder"/> -&gt; <see cref="LogicalOptimizer"/> -&gt; <see cref="AccessPathSelector"/>
    /// (reused via <see cref="PreparedPlanCache"/> when configured on the database or execution options).
    /// </summary>
    public PhysicalPlan? UnifiedPhysicalPlan { get; }

    public int ScanOperatorId { get; }
    public int? SortOperatorId { get; }
    public int? DistinctOrAggregateOperatorId { get; }
    public int? WorkerOperatorId { get; }
    public int? TopOperatorId { get; }
    public int ProjectOperatorId { get; }

    public IReadOnlyList<RewriteDecision> RewriteDecisions => Template.RewriteDecisions;

    /// <summary>Captures a pre-execution diagnostic snapshot directly from the installed template (T-SQL-82).</summary>
    public InstalledPlanDiagnostic CapturePreExecutionDiagnostic() => Template.BeginExecution().CaptureSnapshot();
}

/// <summary>
/// Evaluates all nine Figure F-116 optimizer transformation rules over a bound <see cref="BoundSelect"/> with explicit
/// proof obligations, disposable advisory statistics, workload-family cost modeling, and measured admission gating
/// (II-11 §§32–34, T-SQL-82, T-SQL-83, T-EXPR-31/67..71, T-EVID-32/38/43).
/// </summary>
public static class SqlSpecializationPlanner
{
    public static SpecializedPlanInstallation Install(
        BoundSelect bound,
        ISqlDatabase database,
        SqlSpecializationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(bound);
        ArgumentNullException.ThrowIfNull(database);
        options ??= new SqlSpecializationOptions();

        SqlCostModel costModel = options.CostModel ?? new SqlCostModel();
        CalibratedUnitCosts unitCosts = options.UnitCosts ?? CalibratedUnitCosts.DefaultFor(options.WorkloadFamily);
        MeasuredSpecializationGate gate = options.AdmissionGate ?? new MeasuredSpecializationGate();

        // Advisory disposable statistics: valid ONLY when incarnation matches; NEVER authoritative scan bounds!
        DisposableTableStatistics? activeStats = options.TableStatistics is { } s
            && (options.CurrentIncarnation is null || s.IsValidFor(options.CurrentIncarnation.Value))
            ? s
            : null;

        TableDefinition? primaryTable = bound.Sources.Count == 1 && bound.Sources[0].Subquery is null
            ? bound.Sources[0].Table
            : null;

        double estimatedRows = activeStats is not null
            ? activeStats.EstimatedRowCount
            : primaryTable is not null && primaryTable.RowCount > 0
                ? primaryTable.RowCount
                : 100.0;
        double estimatedRowBytes = activeStats is not null && activeStats.EstimatedAverageRowBytes > 0
            ? activeStats.EstimatedAverageRowBytes
            : primaryTable is not null
                ? CatalogStatisticsProvider.EstimateAverageRowBytes(primaryTable)
                : 64.0;
        double estimatedPages = Math.Max(1.0, (estimatedRows * estimatedRowBytes) / 4096.0);

        bool hasHostOrForeign = bound.Portability.IsNonPortable
            || bound.HostContext is not null
            || (bound.Where is not null && bound.Where.UsesDomainFunctions)
            || bound.ColumnList.Any(static c => c.Program.UsesDomainFunctions);
        bool hasFloatingAggregate = HasFloatingPointAggregate(bound);
        bool hasAnySubquery = bound.Subqueries.Count > 0 || bound.Sources.Any(static src => src.Subquery is not null);
        bool hasInnerJoin = ContainsJoinKind(bound.Tree, JoinKind.Inner);
        bool hasOuterJoin = ContainsJoinKind(bound.Tree, JoinKind.Left) || ContainsJoinKind(bound.Tree, JoinKind.Right);
        bool simpleSingleTableEligible = primaryTable is not null
            && !bound.Grouped
            && !bound.IsUnion
            && !bound.IsCrosstab
            && bound.Predicate != SelectPredicate.Distinct
            && bound.Parameters.Count == 0
            && bound.ParametersFailure is null
            && !hasAnySubquery
            && bound.ComplexExpansionList.Count == 0
            && !bound.WithOwnerAccess
            && !bound.ColumnList.Any(static c => c.ConditionalPlan is not null);
        bool whereHasHostOrArithmeticHazard = options.HasEffectfulOrThrowingPredicate
            || (bound.Where is not null && ExpressionHasHostOrArithmeticHazard(bound.Where, bound.Syntax.Where?.Syntax.Root));
        bool whereHasEffectOrHazard = whereHasHostOrArithmeticHazard
            || (bound.Where is not null && bound.Where.UsesSubqueries);
        bool subqueryHasHazard = bound.Subqueries.Any(static sub =>
            sub.Plan.Portability.IsNonPortable
            || (sub.Plan.Where is not null && ExpressionHasHostOrArithmeticHazard(sub.Plan.Where, sub.Plan.Syntax.Where?.Syntax.Root))
            || sub.Plan.ColumnList.Any(static c => ExpressionHasHostOrArithmeticHazard(c.Program, c.Root)));
        bool projectionHasEffectOrHazard = options.HasEffectfulOrThrowingPredicate
            || bound.ColumnList.Any(c => ExpressionHasHazardOrEffect(c.Program, c.Root));

        var decisions = new List<RewriteDecision>(10);
        var keyDescriptors = new List<string>();
        var nodes = new List<InstalledOperatorNode>();
        int nextOpId = 1;

        int scanOpId = nextOpId++;
        int? filterOpId = bound.Where is not null ? nextOpId++ : null;
        int? joinOpId = bound.Tree is not null ? nextOpId++ : null;
        int? subqueryOpId = hasAnySubquery ? nextOpId++ : null;
        int? workerOpId = null;
        int? distinctOrAggOpId = (bound.Grouped || bound.Predicate == SelectPredicate.Distinct) ? nextOpId++ : null;
        int? sortOpId = bound.Order.Count > 0 ? nextOpId++ : null;
        int? topOpId = bound.Top is not null ? nextOpId++ : null;
        int projectOpId = nextOpId++;

        string primaryTableName = bound.Sources.Count == 1 ? bound.Sources[0].TableName : "";
        // ---------------------------------------------------------------------
        // Figure F-116 Rule 1: Field/parameter comparison -> index range
        // ---------------------------------------------------------------------
        IndexRangeSpec? indexRange = null;
        if (options.EnableIndexRange
            && simpleSingleTableEligible
            && bound.Order.Count == 0
            && bound.Top is null
            && bound.Where is not null)
        {
            RewriteDecision r1 = EvaluateRule1IndexRange(
                bound,
                primaryTable!,
                primaryTableName,
                scanOpId,
                whereHasEffectOrHazard,
                out indexRange);
            decisions.Add(r1);
            if (indexRange is not null)
            {
                keyDescriptors.Add($"IndexRange:{primaryTableName}.Idx#{indexRange.PhysicalIndex.Number}({indexRange.Column.Name})");
            }
        }
        else if (bound.Where is not null)
        {
            decisions.Add(new RewriteDecision(
                RewriteRuleId.FieldParameterComparisonToIndexRange,
                scanOpId,
                Admitted: false,
                IneligibilityReason: !options.EnableIndexRange
                    ? RewriteIneligibilityReason.CostBelowThreshold
                    : whereHasEffectOrHazard
                        ? RewriteIneligibilityReason.EffectfulDemand
                        : RewriteIneligibilityReason.NoMatchingPhysicalIndex,
                PremiseSummary: !options.EnableIndexRange
                    ? "Index-range specialization disabled by options."
                    : "Query shape (multi-source, ORDER BY, TOP, grouped, distinct, or parameterized) retains serial/ordered execution."));
        }

        // ---------------------------------------------------------------------
        // Figure F-116 Rule 2: Native traversal -> ORDER BY satisfaction
        // ---------------------------------------------------------------------
        SortOmissionSpec? sortOmission = null;
        if (sortOpId is int sOpId)
        {
            if (options.EnableSortOmission
                && simpleSingleTableEligible
                && indexRange is null
                && bound.Top is not { Percent: true }
                && !(bound.Top is not null && whereHasEffectOrHazard))
            {
                RewriteDecision r2 = EvaluateRule2SortOmission(bound, primaryTable!, primaryTableName, sOpId, out sortOmission);
                decisions.Add(r2);
                if (sortOmission is not null)
                {
                    keyDescriptors.Add($"OrderIndex:{primaryTableName}.Idx#{sortOmission.PhysicalIndex.Number}({sortOmission.Column.Name}:{(sortOmission.ReverseTraversal ? "DESC" : "ASC")})");
                }
            }
            else
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.NativeTraversalToOrderBySatisfaction,
                    sOpId,
                    Admitted: false,
                    IneligibilityReason: (bound.Top is not null && whereHasEffectOrHazard)
                        ? RewriteIneligibilityReason.EffectfulDemand
                        : RewriteIneligibilityReason.IncompatibleOrdering,
                    PremiseSummary: (bound.Top is not null && whereHasEffectOrHazard)
                        ? "TOP with throwing/effectful WHERE must evaluate full WHERE before cutoff; sort omission withheld (PAR-ERROR)."
                        : "ORDER BY follows grouping, DISTINCT, UNION, join, TOP PERCENT, or sort omission is disabled; retaining explicit sort."));
            }
        }

        // ---------------------------------------------------------------------
        // Figure F-116 Rule 3: Push filter below inner join
        // ---------------------------------------------------------------------
        bool filterPushedInner = false;
        if (hasInnerJoin && bound.Where is not null && joinOpId is int jOpId3)
        {
            if (!options.EnableFilterPushdown)
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.PushFilterBelowInnerJoin,
                    jOpId3,
                    Admitted: false,
                    IneligibilityReason: RewriteIneligibilityReason.CostBelowThreshold,
                    PremiseSummary: "Inner-join filter pushdown disabled by options."));
            }
            else if (whereHasEffectOrHazard || hasHostOrForeign || bound.Where.UsesSubqueries)
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.PushFilterBelowInnerJoin,
                    jOpId3,
                    Admitted: false,
                    IneligibilityReason: RewriteIneligibilityReason.EffectfulDemand,
                    PremiseSummary: "WHERE predicate has host/subquery/throwing evaluation hazard; preserving post-join demand order (T-EXPR-31)."));
            }
            else if (hasOuterJoin)
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.PushFilterBelowInnerJoin,
                    jOpId3,
                    Admitted: false,
                    IneligibilityReason: RewriteIneligibilityReason.UnprovedNullOrRowCoverage,
                    PremiseSummary: "Mixed inner/outer join tree requires outer-join boundary proof before pushing WHERE below inner join."));
            }
            else if (IsSingleSourcePredicate(bound.Where))
            {
                filterPushedInner = true;
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.PushFilterBelowInnerJoin,
                    jOpId3,
                    Admitted: true,
                    IneligibilityReason: RewriteIneligibilityReason.None,
                    PremiseSummary: "Total effect-free single-side predicate admitted below inner join.",
                    ProofEvidence: "Single-slot pure predicate preserves inner-join multiplicity and evaluation order."));
            }
            else
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.PushFilterBelowInnerJoin,
                    jOpId3,
                    Admitted: false,
                    IneligibilityReason: RewriteIneligibilityReason.EffectfulDemand,
                    PremiseSummary: "Predicate spans multiple join sides; cannot push below inner join."));
            }
        }

        // ---------------------------------------------------------------------
        // Figure F-116 Rule 4: Push filter below outer join / reduce to inner
        // ---------------------------------------------------------------------
        if (hasOuterJoin && bound.Where is not null && joinOpId is int jOpId4)
        {
            if (whereHasEffectOrHazard || hasHostOrForeign)
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.PushFilterBelowOuterJoinOrReduce,
                    jOpId4,
                    Admitted: false,
                    IneligibilityReason: RewriteIneligibilityReason.EffectfulDemand,
                    PremiseSummary: "Outer-join WHERE has effectful/throwing hazard; preserving ON-before-WHERE boundary (T-SQL-22)."));
            }
            else if (!options.AllowOuterJoinReductionProof || !options.EnableFilterPushdown)
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.PushFilterBelowOuterJoinOrReduce,
                    jOpId4,
                    Admitted: false,
                    IneligibilityReason: RewriteIneligibilityReason.UnprovedNullOrRowCoverage,
                    PremiseSummary: "Null-extension rejection and demand/effect proofs are not established; preserving original outer join boundary (T-SQL-22)."));
            }
            else
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.PushFilterBelowOuterJoinOrReduce,
                    jOpId4,
                    Admitted: true,
                    IneligibilityReason: RewriteIneligibilityReason.None,
                    PremiseSummary: "Null-rejecting total predicate with explicit proof admitted for outer-to-inner reduction.",
                    ProofEvidence: "Explicit null-extension rejection + pure demand proof."));
            }
        }

        // ---------------------------------------------------------------------
        // Figure F-116 Rule 5: Prune a displayed expression
        // ---------------------------------------------------------------------
        if (options.AllowPruneUnusedExpressionCandidate || projectionHasEffectOrHazard || options.RequiresUpdateProvenance)
        {
            if (options.RequiresUpdateProvenance)
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.PruneDisplayedExpression,
                    projectOpId,
                    Admitted: false,
                    IneligibilityReason: RewriteIneligibilityReason.UpdateProvenanceRequired,
                    PremiseSummary: "Displayed/source column carries update provenance required for mutation mapping; pruning refused."));
            }
            else if (projectionHasEffectOrHazard || hasHostOrForeign)
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.PruneDisplayedExpression,
                    projectOpId,
                    Admitted: false,
                    IneligibilityReason: RewriteIneligibilityReason.EffectfulDemand,
                    PremiseSummary: "Displayed expression carries potential failure, host effect, or diagnostic obligation; retaining evaluation (T-EXPR-31)."));
            }
            else if (options.EnableExpressionPruning && options.AllowPruneUnusedExpressionCandidate)
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.PruneDisplayedExpression,
                    projectOpId,
                    Admitted: true,
                    IneligibilityReason: RewriteIneligibilityReason.None,
                    PremiseSummary: "Provably total, pure, non-provenance unused intermediate expression admitted for pruning.",
                    ProofEvidence: "Zero effects, zero conversion/division hazards, metadata preserved."));
            }
        }

        // ---------------------------------------------------------------------
        // Figure F-116 Rule 6: Reorder inner joins
        // ---------------------------------------------------------------------
        if (hasInnerJoin && joinOpId is int jOpId6)
        {
            if (options.RequiresUpdateProvenance)
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.ReorderInnerJoins,
                    jOpId6,
                    Admitted: false,
                    IneligibilityReason: RewriteIneligibilityReason.UpdateProvenanceRequired,
                    PremiseSummary: "Inner join requires source update provenance; preserving original join tree."));
            }
            else if (whereHasEffectOrHazard || hasHostOrForeign)
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.ReorderInnerJoins,
                    jOpId6,
                    Admitted: false,
                    IneligibilityReason: RewriteIneligibilityReason.EffectfulDemand,
                    PremiseSummary: "Effectful/throwing join or filter predicate creates reorder barrier."));
            }
            else if (!options.EnableJoinReorder || !options.AllowInnerJoinReorderProof)
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.ReorderInnerJoins,
                    jOpId6,
                    Admitted: false,
                    IneligibilityReason: RewriteIneligibilityReason.IncompatibleOrdering,
                    PremiseSummary: "Duplicate/conversion/row-order equivalence across join reorder is unproved; maintaining join order barrier."));
            }
            else
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.ReorderInnerJoins,
                    jOpId6,
                    Admitted: true,
                    IneligibilityReason: RewriteIneligibilityReason.None,
                    PremiseSummary: "Barrier-free pure inner-join region admitted for cost-based reorder.",
                    ProofEvidence: "Equivalent duplicates, conversions, order-independent result, and effect-free ON."));
            }
        }

        // ---------------------------------------------------------------------
        // Figure F-116 Rule 7: Decorrelate / memoize nested query
        // ---------------------------------------------------------------------
        if (subqueryOpId is int subOpId)
        {
            if (options.HasDynamicSchemaOrReentryRisk)
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.DecorrelateOrMemoizeNestedQuery,
                    subOpId,
                    Admitted: false,
                    IneligibilityReason: RewriteIneligibilityReason.DynamicSchemaOrReentry,
                    PremiseSummary: "Dynamic schema or reentrant view invalidation prevents nested-query memoization (T-SQL-26)."));
            }
            else if (hasHostOrForeign || whereHasHostOrArithmeticHazard || subqueryHasHazard)
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.DecorrelateOrMemoizeNestedQuery,
                    subOpId,
                    Admitted: false,
                    IneligibilityReason: RewriteIneligibilityReason.EffectfulDemand,
                    PremiseSummary: "Nested query or outer predicate has host/failure effects; keeping per-occurrence execution (T-SQL-30)."));
            }
            else if (!options.EnableSubqueryDecorrelation || !options.AllowDecorrelationProof)
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.DecorrelateOrMemoizeNestedQuery,
                    subOpId,
                    Admitted: false,
                    IneligibilityReason: RewriteIneligibilityReason.UnprovedCorrelationOrCardinality,
                    PremiseSummary: "Correlation visibility, cardinality, and 3VL Null equivalence are unproved; keeping per-occurrence fallback (T-SQL-26)."));
            }
            else
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.DecorrelateOrMemoizeNestedQuery,
                    subOpId,
                    Admitted: true,
                    IneligibilityReason: RewriteIneligibilityReason.None,
                    PremiseSummary: "Correlation/visibility/cardinality/Null proofs satisfied; decorrelation admitted.",
                    ProofEvidence: "Pure non-reentrant subquery with proved occurrence equivalence."));
            }
        }

        // ---------------------------------------------------------------------
        // Figure F-116 Rule 8: Hash or partition work
        // ---------------------------------------------------------------------
        bool useSpillableHash = false;
        if (distinctOrAggOpId is int hashOpId)
        {
            if (options.HasUncertainEqualityHashRelation)
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.HashOrPartitionWork,
                    hashOpId,
                    Admitted: false,
                    IneligibilityReason: RewriteIneligibilityReason.UncertainEqualityHashRelation,
                    PremiseSummary: "Semantic equality/hash congruence is unproved for key domain; refusing hash specialization."));
            }
            else if (options.HasNonSpillableValues)
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.HashOrPartitionWork,
                    hashOpId,
                    Admitted: false,
                    IneligibilityReason: RewriteIneligibilityReason.NonSpillableValue,
                    PremiseSummary: "Non-spillable interface/object values without owner table prevent hash partitioning."));
            }
            else if (hasFloatingAggregate)
            {
                // Binary64 SUM/AVG/VAR/STDEV cannot fold partial states out of order (F-115, T-SQL-80)!
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.HashOrPartitionWork,
                    hashOpId,
                    Admitted: false,
                    IneligibilityReason: RewriteIneligibilityReason.UnprovedAssociativeFold,
                    PremiseSummary: "Floating-point aggregate forbids parallel/partitioned partial-state folding (Figure F-115, PAR-FOLD); preserving exact serial accumulator steps."));
            }
            else if (!options.EnableSpillableHash)
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.HashOrPartitionWork,
                    hashOpId,
                    Admitted: false,
                    IneligibilityReason: RewriteIneligibilityReason.CostBelowThreshold,
                    PremiseSummary: "Hash/partition specialization disabled by options."));
            }
            else
            {
                useSpillableHash = true;
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.HashOrPartitionWork,
                    hashOpId,
                    Admitted: true,
                    IneligibilityReason: RewriteIneligibilityReason.None,
                    PremiseSummary: "Descriptor-qualified spillable hash distinct/aggregate admitted with exact collision check (W-06/relational-spill).",
                    ProofEvidence: "RelationalHash congruence + SqlKeyComparer collision resolution + preserved step frontier."));
                keyDescriptors.Add($"HashDomain:{bound.Context.DatabaseOrder?.GetType().Name ?? bound.Context.Compare.ToString()}");
            }
        }

        // ---------------------------------------------------------------------
        // Figure F-116 Rule 9: Batch or worker specialization (D-PAR-1, PAR-COST)
        // ---------------------------------------------------------------------
        var serialCounts = new EstimatedOperationCounts(
            NativePageReads: estimatedPages,
            BytesDecodedOrCopied: estimatedRows * estimatedRowBytes,
            ScalarVisits: estimatedRows * Math.Max(1, bound.Columns.Count + (bound.Where is not null ? 1 : 0)),
            ComparisonOrHashProbes: bound.Order.Count > 0 ? estimatedRows * Math.Log2(Math.Max(2, estimatedRows)) : estimatedRows,
            TempIoBytes: bound.Order.Count > 0 && sortOmission is null && options.ExecutionOptions?.Budget is not null
                ? estimatedRows * estimatedRowBytes * 0.5
                : 0.0,
            AllocationRetentionBytes: estimatedRowBytes * Math.Min(estimatedRows, 64),
            SynchronizationCrossings: 0.0,
            PlanConstructionUnits: 1.0);

        int intervalCount = (int)Math.Max(1, Math.Ceiling(estimatedRows / Math.Max(1, options.WorkerIntervalRows)));
        var workerCounts = new EstimatedOperationCounts(
            NativePageReads: estimatedPages,
            BytesDecodedOrCopied: estimatedRows * estimatedRowBytes * 0.55,
            ScalarVisits: estimatedRows * Math.Max(1, bound.Columns.Count) * 0.50,
            ComparisonOrHashProbes: serialCounts.ComparisonOrHashProbes * 0.70,
            TempIoBytes: serialCounts.TempIoBytes,
            AllocationRetentionBytes: Math.Min(options.MaxOutOfOrderBytes, options.MaxOutOfOrderItems * options.WorkerIntervalRows * estimatedRowBytes),
            SynchronizationCrossings: Math.Min(intervalCount, 8),
            PlanConstructionUnits: 2.0);

        SqlCostBreakdown serialCost = costModel.Estimate(serialCounts, unitCosts);
        SqlCostBreakdown workerCost = costModel.Estimate(workerCounts, unitCosts);

        bool useWorkerPreparation = false;
        bool usePureDecodeIntoSerialAggregate = false;
        SpecializationGateDecision? workerGateDecision = null;

        int workerTargetOpId = distinctOrAggOpId ?? scanOpId;
        if (!options.EnableWorkerPreparation)
        {
            decisions.Add(new RewriteDecision(
                RewriteRuleId.BatchOrWorkerSpecialization,
                workerTargetOpId,
                Admitted: false,
                IneligibilityReason: RewriteIneligibilityReason.CostBelowThreshold,
                PremiseSummary: "Batch/worker specialization disabled by options."));
        }
        else if (options.HasDynamicSchemaOrReentryRisk)
        {
            decisions.Add(new RewriteDecision(
                RewriteRuleId.BatchOrWorkerSpecialization,
                workerTargetOpId,
                Admitted: false,
                IneligibilityReason: RewriteIneligibilityReason.DynamicSchemaOrReentry,
                PremiseSummary: "Dynamic schema or reentrant invalidation risk withholds worker specialization."));
        }
        else if (hasHostOrForeign || options.HasEffectfulOrThrowingPredicate)
        {
            workerGateDecision = gate.Evaluate(
                options.WorkloadFamily,
                SpecializationCandidateVariant.OneWorker,
                serialEquivalenceCertified: false,
                hasForeignOrHostCalls: true,
                serialCost,
                workerCost,
                options.AaNoiseControl,
                isObservedLiveHardwareBenchmark: unitCosts.IsObservedLiveHardwareBenchmark,
                isSingleRowMoveNext: options.IsSingleRowMoveNext);
            decisions.Add(new RewriteDecision(
                RewriteRuleId.BatchOrWorkerSpecialization,
                workerTargetOpId,
                Admitted: false,
                IneligibilityReason: RewriteIneligibilityReason.ForeignCallbackOnWorkerDisallowed,
                PremiseSummary: "D-PAR-1 forbids host/COM/UDF/effectful work on internal workers; retaining blocking caller path."));
        }
        else
        {
            // Parallel preparation feeding the caller's exact serial accumulator preserves F-115 even for Double SUM;
            // parallel partial-state folding was already explicitly refused above.
            bool singleTablePureCandidate = primaryTable is not null && !bound.IsUnion && !bound.IsCrosstab && !hasAnySubquery;
            bool serialEquivCertified = singleTablePureCandidate;
            workerGateDecision = gate.Evaluate(
                options.WorkloadFamily,
                SpecializationCandidateVariant.MultiWorker,
                serialEquivalenceCertified: serialEquivCertified,
                hasForeignOrHostCalls: false,
                serialCost,
                workerCost,
                options.AaNoiseControl,
                isObservedLiveHardwareBenchmark: unitCosts.IsObservedLiveHardwareBenchmark,
                isSingleRowMoveNext: options.IsSingleRowMoveNext);

            if (workerGateDecision.Admitted)
            {
                useWorkerPreparation = true;
                usePureDecodeIntoSerialAggregate = hasFloatingAggregate;
                workerOpId = nextOpId++;
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.BatchOrWorkerSpecialization,
                    workerOpId.Value,
                    Admitted: true,
                    IneligibilityReason: RewriteIneligibilityReason.None,
                    PremiseSummary: hasFloatingAggregate
                        ? "Admitted pure worker decode/preparation feeding caller-ordered serial Double accumulator (F-115, PAR-FOLD)."
                        : "Admitted bounded pure worker preparation with certified serial equivalence and positive measured net gain.",
                    ProofEvidence: workerGateDecision.Rationale));
            }
            else
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.BatchOrWorkerSpecialization,
                    workerTargetOpId,
                    Admitted: false,
                    IneligibilityReason: workerGateDecision.IneligibilityReason,
                    PremiseSummary: workerGateDecision.Rationale));
            }
        }

        // ---------------------------------------------------------------------
        // Assemble immutable InstalledOperatorNode graph (II-11 §32, T-SQL-82)
        // ---------------------------------------------------------------------
        string primarySourceName = primaryTable is not null && primaryTableName.Length > 0
            ? primaryTableName
            : (bound.Sources.Count > 0 ? bound.Sources[0].ScopeName : "<constant>");
        PlanOperatorKind scanKind = indexRange is not null
            ? PlanOperatorKind.IndexSeek
            : sortOmission is not null
                ? PlanOperatorKind.IndexScan
                : PlanOperatorKind.TableScan;
        PlanImplementationKind scanImpl = indexRange is not null
            ? PlanImplementationKind.IndexRange
            : sortOmission is not null
                ? PlanImplementationKind.SortOmitted
                : PlanImplementationKind.Serial;
        string scanSegment = indexRange is not null
            ? $"idx-seek:{primarySourceName}#{indexRange.PhysicalIndex.Number}"
            : sortOmission is not null
                ? $"idx-scan:{primarySourceName}#{sortOmission.PhysicalIndex.Number}"
                : $"table-scan:{primarySourceName}";

        nodes.Add(new InstalledOperatorNode(
            OperatorId: scanOpId,
            SegmentId: scanSegment,
            Kind: scanKind,
            ChosenImplementation: scanImpl,
            ChildOperatorIds: [],
            SourceName: primarySourceName,
            Detail: indexRange is not null
                ? $"IndexRange({indexRange.Column.Name}: [{indexRange.LowerBound?.ToString() ?? "-inf"}, {indexRange.UpperBound?.ToString() ?? "+inf"}], residual={indexRange.RetainResidualPredicate})"
                : sortOmission is not null
                    ? $"OrderedIndexScan({sortOmission.Column.Name}, reverse={sortOmission.ReverseTraversal})"
                    : "TableStorageScan",
            PredictedCardinality: estimatedRows,
            WasExecuted: false,
            WasReplacedByFallback: false));

        int currentTail = scanOpId;

        if (joinOpId is int jId)
        {
            nodes.Add(new InstalledOperatorNode(
                OperatorId: jId,
                SegmentId: "join-nested-loop",
                Kind: PlanOperatorKind.Join,
                ChosenImplementation: filterPushedInner ? PlanImplementationKind.FilterPushed : PlanImplementationKind.Serial,
                ChildOperatorIds: [currentTail],
                SourceName: primarySourceName,
                Detail: hasOuterJoin ? "OuterJoin(boundary-preserved)" : "InnerJoin",
                PredictedCardinality: estimatedRows,
                WasExecuted: false,
                WasReplacedByFallback: false));
            currentTail = jId;
        }

        if (workerOpId is int wId)
        {
            nodes.Add(new InstalledOperatorNode(
                OperatorId: wId,
                SegmentId: "worker-prepare",
                Kind: PlanOperatorKind.WorkerPrepare,
                ChosenImplementation: PlanImplementationKind.WorkerPrepared,
                ChildOperatorIds: [currentTail],
                SourceName: primarySourceName,
                Detail: $"BoundedOrderedWorker(items<={options.MaxOutOfOrderItems}, bytes<={options.MaxOutOfOrderBytes}, pure=QualifiedDecodeAndPrimitive)",
                PredictedCardinality: estimatedRows,
                WasExecuted: false,
                WasReplacedByFallback: false));
            currentTail = wId;
        }

        if (filterOpId is int fId)
        {
            nodes.Add(new InstalledOperatorNode(
                OperatorId: fId,
                SegmentId: indexRange is { RetainResidualPredicate: true } ? "filter-residual" : "filter-where",
                Kind: PlanOperatorKind.Filter,
                ChosenImplementation: filterPushedInner ? PlanImplementationKind.FilterPushed : PlanImplementationKind.Serial,
                ChildOperatorIds: [currentTail],
                SourceName: primarySourceName,
                Detail: indexRange is { RetainResidualPredicate: true } ? "ResidualWhereFilter" : "WhereFilter",
                PredictedCardinality: estimatedRows * 0.5,
                WasExecuted: false,
                WasReplacedByFallback: false));
            currentTail = fId;
        }

        if (subqueryOpId is int subId)
        {
            nodes.Add(new InstalledOperatorNode(
                OperatorId: subId,
                SegmentId: "subquery-per-occurrence",
                Kind: PlanOperatorKind.Subquery,
                ChosenImplementation: PlanImplementationKind.Serial,
                ChildOperatorIds: [currentTail],
                SourceName: primarySourceName,
                Detail: "PerOccurrenceSubquery",
                PredictedCardinality: estimatedRows,
                WasExecuted: false,
                WasReplacedByFallback: false));
            currentTail = subId;
        }

        if (distinctOrAggOpId is int daId)
        {
            PlanOperatorKind daKind = bound.Grouped ? PlanOperatorKind.HashAggregate : PlanOperatorKind.HashDistinct;
            PlanImplementationKind daImpl = useSpillableHash ? PlanImplementationKind.HashSpillable : PlanImplementationKind.Serial;
            nodes.Add(new InstalledOperatorNode(
                OperatorId: daId,
                SegmentId: bound.Grouped ? "aggregate-serial-ordered" : (useSpillableHash ? "distinct-spillable-hash" : "distinct-serial"),
                Kind: daKind,
                ChosenImplementation: daImpl,
                ChildOperatorIds: [currentTail],
                SourceName: primarySourceName,
                Detail: bound.Grouped
                    ? (hasFloatingAggregate ? "GroupedAggregate(SerialDoubleFold-F115)" : "GroupedAggregate")
                    : "Distinct",
                PredictedCardinality: Math.Max(1.0, estimatedRows * 0.25),
                WasExecuted: false,
                WasReplacedByFallback: false));
            currentTail = daId;
        }

        if (sortOpId is int soId)
        {
            nodes.Add(new InstalledOperatorNode(
                OperatorId: soId,
                SegmentId: sortOmission is not null ? "sort-omitted-by-index" : "external-merge-sort",
                Kind: PlanOperatorKind.Sort,
                ChosenImplementation: sortOmission is not null ? PlanImplementationKind.SortOmitted : PlanImplementationKind.Serial,
                ChildOperatorIds: [currentTail],
                SourceName: primarySourceName,
                Detail: sortOmission is not null
                    ? $"SortOmitted(Index#{sortOmission.PhysicalIndex.Number})"
                    : "StableExternalMergeSort",
                PredictedCardinality: estimatedRows,
                WasExecuted: false,
                WasReplacedByFallback: false));
            currentTail = soId;
        }

        if (topOpId is int tId && bound.Top is { } topClause)
        {
            nodes.Add(new InstalledOperatorNode(
                OperatorId: tId,
                SegmentId: "top-cutoff-with-ties",
                Kind: PlanOperatorKind.Top,
                ChosenImplementation: PlanImplementationKind.Serial,
                ChildOperatorIds: [currentTail],
                SourceName: primarySourceName,
                Detail: $"Top({topClause.Count}{(topClause.Percent ? " PERCENT" : "")})",
                PredictedCardinality: topClause.Percent ? estimatedRows * (topClause.Count / 100.0) : Math.Min(estimatedRows, topClause.Count),
                WasExecuted: false,
                WasReplacedByFallback: false));
            currentTail = tId;
        }

        nodes.Add(new InstalledOperatorNode(
            OperatorId: projectOpId,
            SegmentId: "project-caller-serial",
            Kind: PlanOperatorKind.Project,
            ChosenImplementation: PlanImplementationKind.Serial,
            ChildOperatorIds: [currentTail],
            SourceName: primarySourceName,
            Detail: $"Project({bound.Columns.Count} cols, caller-thread-only)",
            PredictedCardinality: estimatedRows,
            WasExecuted: false,
            WasReplacedByFallback: false));

        string demandPolicy = bound.Top is not null
            ? "TopEarlyStopWithTies"
            : bound.Grouped || bound.Order.Count > 0 || bound.Predicate == SelectPredicate.Distinct
                ? "MaterializeAllDemanded"
                : "IncrementalScalarStream";
        string deliveredOrdering = sortOmission is not null
            ? $"IndexOrder({sortOmission.Column.Name} {(sortOmission.ReverseTraversal ? "DESC" : "ASC")})"
            : bound.Order.Count > 0
                ? $"ExplicitOrderBy({bound.Order.Count} keys)"
                : "TableStorageOrder";
        string resourceCaps = options.ExecutionOptions?.Budget is { } b
            ? $"Budget(ordinary={b.OrdinaryLimitBytes},cleanup={b.CleanupReserveBytes},temp={(options.ExecutionOptions.TempStore is not null ? "enabled" : "none")})"
            : "ResidentDefault";

        var template = new InstalledPlanTemplate(
            planGeneration: options.PlanGeneration,
            bindingContextId: $"lcid={bound.Context.Lcid},cmp={bound.Context.Compare},use={bound.Context.Use},family={options.WorkloadFamily}",
            logicalDemandPolicy: demandPolicy,
            deliveredOrdering: deliveredOrdering,
            keyDescriptors: keyDescriptors,
            resourceCapabilities: resourceCaps,
            operatorGraph: nodes,
            rewriteDecisions: decisions);

        SqlCostBreakdown selectedCost = useWorkerPreparation ? workerCost : serialCost;

        // Unify with the W-14 cost-based planner (reusing PreparedPlanCache when no custom CostModel/TableStatistics override is supplied).
        ResultKind unifiedCursorKind = options.RequiresUpdateProvenance ? ResultKind.Dynaset : ResultKind.Snapshot;
        bool hasCustomPlanInputs = options.CostModel is not null || options.TableStatistics is not null;
        PhysicalPlan unifiedPhysicalPlan;
        PreparedPlanCache? activeCache = hasCustomPlanInputs ? null : (options.ExecutionOptions?.PlanCache ?? database.PlanCache);
        if (activeCache is not null)
        {
            unifiedPhysicalPlan = activeCache.GetOrPlan(
                bound,
                database,
                unifiedCursorKind,
                options.WorkloadFamily,
                schemaGenerationOverride: options.PlanGeneration > 1 ? options.PlanGeneration : null).PhysicalPlan;
        }
        else
        {
            LogicalPlan logical = LogicalPlanBuilder.Build(bound, database, unifiedCursorKind);
            OptimizedLogicalPlan optimized = LogicalOptimizer.Optimize(logical);
            var selector = new AccessPathSelector(costModel: costModel);
            unifiedPhysicalPlan = selector.Plan(optimized, options.WorkloadFamily, planGeneration: options.PlanGeneration);
        }

        return new SpecializedPlanInstallation(
            bound: bound,
            template: template,
            workloadFamily: options.WorkloadFamily,
            indexRange: indexRange,
            sortOmission: sortOmission,
            useWorkerPreparation: useWorkerPreparation,
            useSpillableHash: useSpillableHash,
            usePureDecodeIntoSerialAggregate: usePureDecodeIntoSerialAggregate,
            workerGateDecision: workerGateDecision,
            serialCostEstimate: serialCost,
            selectedCostEstimate: selectedCost,
            scanOperatorId: scanOpId,
            sortOperatorId: sortOpId,
            distinctOrAggregateOperatorId: distinctOrAggOpId,
            workerOperatorId: workerOpId,
            topOperatorId: topOpId,
            projectOperatorId: projectOpId,
            unifiedPhysicalPlan: unifiedPhysicalPlan);
    }

    private static RewriteDecision EvaluateRule1IndexRange(
        BoundSelect bound,
        TableDefinition table,
        string tableName,
        int scanOpId,
        bool whereHasEffectOrHazard,
        out IndexRangeSpec? spec)
    {
        spec = null;
        SyntaxNode? root = bound.Syntax.Where?.Syntax.Root;
        if (root is null)
        {
            return new RewriteDecision(
                RewriteRuleId.FieldParameterComparisonToIndexRange,
                scanOpId,
                Admitted: false,
                IneligibilityReason: RewriteIneligibilityReason.NoMatchingPhysicalIndex,
                PremiseSummary: "No WHERE syntax tree available for index range lowering.");
        }

        // Check if WHERE compares a Text column (unproved text range unless exact qualified text range).
        if (ContainsTextComparisonOnIndexedColumn(table, root))
        {
            return new RewriteDecision(
                RewriteRuleId.FieldParameterComparisonToIndexRange,
                scanOpId,
                Admitted: false,
                IneligibilityReason: RewriteIneligibilityReason.UnprovedTextRange,
                PremiseSummary: "Lossy or collation-sensitive Text comparison cannot lower to an unproved index range (T-SQL-16).");
        }

        if (whereHasEffectOrHazard)
        {
            return new RewriteDecision(
                RewriteRuleId.FieldParameterComparisonToIndexRange,
                scanOpId,
                Admitted: false,
                IneligibilityReason: RewriteIneligibilityReason.EffectfulDemand,
                PremiseSummary: "WHERE predicate contains field-side arithmetic/overflow/host hazard; index range lowering withheld (T-SQL-17).");
        }

        var conjuncts = new List<SyntaxNode>();
        LogicalPlanBuilder.FlattenAnd(root, conjuncts);

        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        bool sawIgnoreNullsCandidate = false;

        foreach (PhysicalIndex pi in table.PhysicalIndexes)
        {
            if (pi.Columns.Count != 1 || !pi.Columns[0].Ascending)
            {
                continue;
            }
            ColumnDescriptor? col = CatalogStatisticsProvider.FindColumnByPhysicalNumber(table, pi.Columns[0].PhysicalNumber);
            if (col is null || col.TypeCode is not (NativeTypes.Byte or NativeTypes.Integer or NativeTypes.Long))
            {
                continue;
            }

            long? lower = null;
            bool lowerExcl = false;
            long? upper = null;
            bool upperExcl = false;
            bool matchedAny = false;
            bool hasResidual = false;

            foreach (SyntaxNode conj in conjuncts)
            {
                if (TryExtractIntegerBound(col, conj, out long? bLow, out bool bLowExcl, out long? bHigh, out bool bHighExcl))
                {
                    matchedAny = true;
                    if (bLow is long l && (lower is null || l > lower.Value || (l == lower.Value && bLowExcl)))
                    {
                        lower = l;
                        lowerExcl = bLowExcl;
                    }
                    if (bHigh is long h && (upper is null || h < upper.Value || (h == upper.Value && bHighExcl)))
                    {
                        upper = h;
                        upperExcl = bHighExcl;
                    }
                }
                else
                {
                    hasResidual = true;
                }
            }

            if (!matchedAny)
            {
                continue;
            }
            if (pi.IgnoreNulls(idxRules))
            {
                sawIgnoreNullsCandidate = true;
                continue;
            }

            spec = new IndexRangeSpec(pi, col, lower, lowerExcl, upper, upperExcl, hasResidual);
            return new RewriteDecision(
                RewriteRuleId.FieldParameterComparisonToIndexRange,
                scanOpId,
                Admitted: true,
                IneligibilityReason: RewriteIneligibilityReason.None,
                PremiseSummary: $"Admitted qualified integer index range on {tableName}.{col.Name} (Index#{pi.Number}, residual={hasResidual}).",
                ProofEvidence: "Typed comparison-to-key inclusion, non-IgnoreNulls full row coverage, and pure demand compatibility.");
        }

        return new RewriteDecision(
            RewriteRuleId.FieldParameterComparisonToIndexRange,
            scanOpId,
            Admitted: false,
            IneligibilityReason: sawIgnoreNullsCandidate
                ? RewriteIneligibilityReason.UnprovedNullOrRowCoverage
                : RewriteIneligibilityReason.NoMatchingPhysicalIndex,
            PremiseSummary: sawIgnoreNullsCandidate
                ? "Matching index has IgnoreNulls=true; full row coverage is unproved (T-SQL-15)."
                : "No qualifying single-column integer index matches WHERE comparison.");
    }

    private static RewriteDecision EvaluateRule2SortOmission(
        BoundSelect bound,
        TableDefinition table,
        string tableName,
        int sortOpId,
        out SortOmissionSpec? spec)
    {
        spec = null;
        if (bound.Order.Count != 1)
        {
            return new RewriteDecision(
                RewriteRuleId.NativeTraversalToOrderBySatisfaction,
                sortOpId,
                Admitted: false,
                IneligibilityReason: RewriteIneligibilityReason.IncompatibleOrdering,
                PremiseSummary: $"Multi-key ORDER BY ({bound.Order.Count} keys) lacks a single-index order/tie proof; retaining explicit sort.");
        }

        OrderKey key = bound.Order[0];
        if (key.MemoPrefix || key.CoerceToText || key.Program.BareField is not { Source: 0 } bare)
        {
            return new RewriteDecision(
                RewriteRuleId.NativeTraversalToOrderBySatisfaction,
                sortOpId,
                Admitted: false,
                IneligibilityReason: RewriteIneligibilityReason.IncompatibleOrdering,
                PremiseSummary: "ORDER BY expression is computed or coerced rather than a direct indexed column; retaining explicit sort.");
        }

        ColumnDescriptor col = bare.Column;
        if (col.TypeCode is NativeTypes.Text or NativeTypes.Memo)
        {
            return new RewriteDecision(
                RewriteRuleId.NativeTraversalToOrderBySatisfaction,
                sortOpId,
                Admitted: false,
                IneligibilityReason: RewriteIneligibilityReason.UnprovedTextRange,
                PremiseSummary: $"Text ORDER BY column '{col.Name}' requires collation/tie proof beyond lossy native key bytes (T-SQL-16).");
        }

        if (col.TypeCode is not (NativeTypes.Byte or NativeTypes.Integer or NativeTypes.Long))
        {
            return new RewriteDecision(
                RewriteRuleId.NativeTraversalToOrderBySatisfaction,
                sortOpId,
                Admitted: false,
                IneligibilityReason: RewriteIneligibilityReason.IncompatibleOrdering,
                PremiseSummary: $"ORDER BY column '{col.Name}' (type {col.TypeCode}) has no proved native-traversal order equivalence.");
        }

        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        bool sawIgnoreNulls = false;
        bool sawNonUniqueTies = false;
        foreach (PhysicalIndex pi in table.PhysicalIndexes)
        {
            if (pi.Columns.Count != 1 || pi.Columns[0].PhysicalNumber != col.PhysicalNumber)
            {
                continue;
            }
            if (pi.IgnoreNulls(idxRules))
            {
                sawIgnoreNulls = true;
                continue;
            }
            if (!pi.Unique(idxRules))
            {
                // Duplicate keys can have recordset-type-dependent tie orders (T-SQL-56, R-SORT-3);
                // omit sort ONLY when the index is unique (no ties can ever diverge!).
                sawNonUniqueTies = true;
                continue;
            }

            bool indexAsc = pi.Columns[0].Ascending;
            bool reverse = indexAsc == key.Descending;
            spec = new SortOmissionSpec(pi, col, reverse);
            return new RewriteDecision(
                RewriteRuleId.NativeTraversalToOrderBySatisfaction,
                sortOpId,
                Admitted: true,
                IneligibilityReason: RewriteIneligibilityReason.None,
                PremiseSummary: $"Admitted sort omission using unique non-IgnoreNulls index #{pi.Number} on {tableName}.{col.Name} (reverse={reverse}).",
                ProofEvidence: "Full integer semantic order, direction, Null inclusion, and uniqueness (zero tie ambiguity) proved.");
        }

        return new RewriteDecision(
            RewriteRuleId.NativeTraversalToOrderBySatisfaction,
            sortOpId,
            Admitted: false,
            IneligibilityReason: sawIgnoreNulls
                ? RewriteIneligibilityReason.UnprovedNullOrRowCoverage
                : RewriteIneligibilityReason.IncompatibleOrdering,
            PremiseSummary: sawIgnoreNulls
                ? $"Index on '{col.Name}' has IgnoreNulls=true; Null rows would be omitted."
                : sawNonUniqueTies
                    ? $"Index on '{col.Name}' is non-unique; tie order requires explicit sort proof."
                    : $"No matching unique index on '{col.Name}' to satisfy ORDER BY.");
    }

    private static bool HasFloatingPointAggregate(BoundSelect bound)
    {
        for (int i = 0; i < bound.Aggregates.Count; i++)
        {
            AggregateSpec agg = bound.Aggregates[i];
            if (!SerialDoubleFoldEnforcer.CanUseParallelPartialStateFold(agg.Kind, agg.FloatingInput, out RewriteIneligibilityReason r)
                && r == RewriteIneligibilityReason.UnprovedAssociativeFold)
            {
                return true;
            }
        }
        return false;
    }

    private static bool ContainsJoinKind(SourceNode? node, JoinKind kind) => node switch
    {
        JoinNode j => j.Kind == kind || ContainsJoinKind(j.Left, kind) || ContainsJoinKind(j.Right, kind),
        CrossNode c => c.Items.Exists(item => ContainsJoinKind(item, kind)),
        _ => false,
    };

    private static bool IsSingleSourcePredicate(BoundExpression expr)
    {
        if (expr.Fields.Count == 0)
        {
            return false;
        }
        int firstSource = expr.Fields[0].Source;
        for (int i = 1; i < expr.Fields.Count; i++)
        {
            if (expr.Fields[i].Source != firstSource)
            {
                return false;
            }
        }
        return true;
    }

    private static bool ExpressionHasHostOrArithmeticHazard(BoundExpression expr, SyntaxNode? syntax)
    {
        if (expr.Portability.IsNonPortable || expr.UsesDomainFunctions)
        {
            return true;
        }
        return syntax is not null && SyntaxContainsDivisionOrCall(syntax);
    }

    private static bool ExpressionHasHazardOrEffect(BoundExpression expr, SyntaxNode? syntax) =>
        expr.UsesSubqueries || ExpressionHasHostOrArithmeticHazard(expr, syntax);

    private static bool SyntaxContainsDivisionOrCall(SyntaxNode node)
    {
        if (node.Kind == SyntaxKind.Binary
            && node.Operation is ScalarOperation.Divide or ScalarOperation.IntegerDivide or ScalarOperation.Modulo or ScalarOperation.Power)
        {
            return true;
        }
        if (node.Kind == SyntaxKind.Call)
        {
            return true;
        }
        if (node.Left is not null && SyntaxContainsDivisionOrCall(node.Left))
        {
            return true;
        }
        if (node.Right is not null && SyntaxContainsDivisionOrCall(node.Right))
        {
            return true;
        }
        if (node.Items.Count > 0)
        {
            for (int i = 0; i < node.Items.Count; i++)
            {
                if (SyntaxContainsDivisionOrCall(node.Items[i]))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool ContainsTextComparisonOnIndexedColumn(TableDefinition table, SyntaxNode node)
    {
        if ((node.Kind == SyntaxKind.Binary
             && node.Operation is ScalarOperation.Equal or ScalarOperation.NotEqual or ScalarOperation.Less or ScalarOperation.LessOrEqual or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual)
            || node.Kind == SyntaxKind.Like)
        {
            if (MatchesColumnType(table, node.Left, NativeTypes.Text) || MatchesColumnType(table, node.Right, NativeTypes.Text)
                || MatchesColumnType(table, node.Left, NativeTypes.Memo) || MatchesColumnType(table, node.Right, NativeTypes.Memo))
            {
                return true;
            }
        }
        if (node.Left is not null && ContainsTextComparisonOnIndexedColumn(table, node.Left))
        {
            return true;
        }
        if (node.Right is not null && ContainsTextComparisonOnIndexedColumn(table, node.Right))
        {
            return true;
        }
        return false;
    }

    private static bool MatchesColumnType(TableDefinition table, SyntaxNode? node, byte typeCode)
    {
        if (node is not { Kind: SyntaxKind.Name, Text: { } raw })
        {
            return false;
        }
        int dot = raw.LastIndexOf('.');
        string name = NullSafety.StripBrackets(dot >= 0 ? raw[(dot + 1)..] : raw);
        ColumnDescriptor? col = table.Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        return col is not null && col.TypeCode == typeCode;
    }

    private static bool TryExtractIntegerBound(
        ColumnDescriptor column,
        SyntaxNode node,
        out long? low,
        out bool lowExclusive,
        out long? high,
        out bool highExclusive)
    {
        low = null;
        lowExclusive = false;
        high = null;
        highExclusive = false;

        if (node.Kind == SyntaxKind.Between && !node.Negated && node.Left is not null && node.Items.Count == 2)
        {
            if (IsColumnRef(column, node.Left)
                && TryReadIntegerLiteral(node.Items[0], column.TypeCode, out long b1)
                && TryReadIntegerLiteral(node.Items[1], column.TypeCode, out long b2))
            {
                low = Math.Min(b1, b2);
                high = Math.Max(b1, b2);
                return true;
            }
            return false;
        }

        if (node.Kind != SyntaxKind.Binary || node.Left is null || node.Right is null)
        {
            return false;
        }

        ScalarOperation op = node.Operation;
        long val;
        bool flipped = false;
        if (IsColumnRef(column, node.Left) && TryReadIntegerLiteral(node.Right, column.TypeCode, out val))
        {
            flipped = false;
        }
        else if (IsColumnRef(column, node.Right) && TryReadIntegerLiteral(node.Left, column.TypeCode, out val))
        {
            flipped = true;
        }
        else
        {
            return false;
        }

        if (flipped)
        {
            op = op switch
            {
                ScalarOperation.Less => ScalarOperation.Greater,
                ScalarOperation.LessOrEqual => ScalarOperation.GreaterOrEqual,
                ScalarOperation.Greater => ScalarOperation.Less,
                ScalarOperation.GreaterOrEqual => ScalarOperation.LessOrEqual,
                _ => op,
            };
        }

        switch (op)
        {
            case ScalarOperation.Equal:
                low = val;
                high = val;
                return true;
            case ScalarOperation.Greater:
                low = val;
                lowExclusive = true;
                return true;
            case ScalarOperation.GreaterOrEqual:
                low = val;
                return true;
            case ScalarOperation.Less:
                high = val;
                highExclusive = true;
                return true;
            case ScalarOperation.LessOrEqual:
                high = val;
                return true;
            default:
                return false;
        }
    }

    private static bool IsColumnRef(ColumnDescriptor col, SyntaxNode node)
    {
        if (node.Kind != SyntaxKind.Name || node.Text is null)
        {
            return false;
        }
        int dot = node.Text.LastIndexOf('.');
        string name = NullSafety.StripBrackets(dot >= 0 ? node.Text[(dot + 1)..] : node.Text);
        return string.Equals(name, col.Name, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryReadIntegerLiteral(SyntaxNode node, byte columnTypeCode, out long value)
    {
        if (!TryReadRawIntegerLiteral(node, out long raw))
        {
            value = 0;
            return false;
        }
        bool inRange = columnTypeCode switch
        {
            NativeTypes.Byte => raw is >= byte.MinValue and <= byte.MaxValue,
            NativeTypes.Integer => raw is >= short.MinValue and <= short.MaxValue,
            NativeTypes.Long => raw is >= int.MinValue and <= int.MaxValue,
            _ => false,
        };
        if (!inRange)
        {
            value = 0;
            return false;
        }
        value = raw;
        return true;
    }

    private static bool TryReadRawIntegerLiteral(SyntaxNode node, out long value)
    {
        if (node.Kind == SyntaxKind.Literal && node.Literal == LiteralKind.Number)
        {
            if (node.Value.Vt == (ushort)CalcDb.Foundation.VarType.I4)
            {
                value = (int)node.Value.Int64;
                return true;
            }
            if (node.Value.Vt == (ushort)CalcDb.Foundation.VarType.I2)
            {
                value = (short)node.Value.Int64;
                return true;
            }
            if (node.Text is not null
                && long.TryParse(node.Text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value))
            {
                return true;
            }
        }
        if (node.Kind == SyntaxKind.Unary && node.Operation == ScalarOperation.Negate && node.Left is not null
            && TryReadRawIntegerLiteral(node.Left, out long inner)
            && inner != long.MinValue)
        {
            value = -inner;
            return true;
        }
        value = 0;
        return false;
    }
}
