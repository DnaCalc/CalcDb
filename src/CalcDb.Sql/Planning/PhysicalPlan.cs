using System.Collections.Immutable;
using System.Text;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Sql.Specialization;

namespace CalcDb.Sql.Planning;

/// <summary>Unified physical operator vocabulary across W-14 Phases 2–4 (Book v1.3 II-11 §§32–33).</summary>
public enum PhysicalOperatorKind : byte
{
    TableScan = 0,
    IndexSeek = 1,
    MultiIndexSeek = 2,
    CoveringIndexScan = 3,
    IndexOnlyExtrema = 4,
    Filter = 5,
    Project = 6,
    Sort = 7,
    TopNHeap = 8,
    Aggregate = 9,
    Distinct = 10,
    NestedLoopJoin = 11,
    IndexedNestedLoopJoin = 12,
    GraceHashJoin = 13,
    MergeJoin = 14,
    SetOp = 15,
    Crosstab = 16,
    Values = 17,
    DerivedScope = 18,
    SubqueryApply = 19,
    ComplexUnnest = 20,
}

/// <summary>Kind of index-only extrema resolved without reading base data pages (II-11 §33, W-14 Phase 2).</summary>
public enum IndexExtremaKind : byte
{
    Min = 0,
    Max = 1,
    CountStar = 2,
}

/// <summary>Discriminated value source for a sargable index seek/range bound (Book v1.3 II-11 §3, W-14 C-3).</summary>
public enum SargableBoundKind : byte
{
    /// <summary>Compile-time literal constant (including negated numeric literal).</summary>
    Literal = 0,

    /// <summary>Query parameter bound at <c>Operator.Open</c> from the parameter frame (<c>[p]</c>, <c>?</c>, etc.).</summary>
    ParameterSlot = 1,

    /// <summary>Column-free <see cref="EffectClass.PureTotal"/> expression evaluated once at <c>Operator.Open</c>.</summary>
    PureExpression = 2,
}

/// <summary>Comparison role of a <see cref="SargableBoundSpec"/> on an indexed column (Book v1.3 II-11 §3, W-14 C-3).</summary>
public enum SargableBoundOperator : byte
{
    Equal = 0,
    GreaterThan = 1,
    GreaterThanOrEqual = 2,
    LessThan = 3,
    LessThanOrEqual = 4,
    InListElement = 5,
}

/// <summary>
/// Discriminated/tagged sargable index bound specification attached to <see cref="AccessPathCandidate"/> and
/// <see cref="PhysicalPlanNode"/> so parameterized and pure-expression predicates plan <c>IndexSeek</c>,
/// <c>MultiIndexSeek</c>, and <c>CoveringIndexScan</c> without falling back to <c>TableScan</c>
/// (Book v1.3 II-11 §3, W-14 C-3).
/// </summary>
public sealed record SargableBoundSpec(
    SargableBoundKind Kind,
    SargableBoundOperator Operator,
    int ColumnPhysicalNumber,
    string ExpressionText,
    SyntaxNode? ValueSyntax = null,
    int ParameterIndex = -1,
    string? ParameterName = null,
    int ParameterDaoType = 0,
    ExpressionProgram? PureExpression = null,
    ExpressionProgram? CompiledExpression = null,
    ConstantEntry? LiteralConstant = null,
    int BetweenGroupId = 0)
{
    public bool IsLiteral => Kind == SargableBoundKind.Literal;
    public bool IsParameter => Kind == SargableBoundKind.ParameterSlot;
    public bool IsPureExpression => Kind == SargableBoundKind.PureExpression;

    public static SargableBoundSpec Literal(
        SargableBoundOperator op,
        int columnPhysicalNumber,
        SyntaxNode syntax,
        string? expressionText = null,
        ConstantEntry? literalConstant = null) =>
        new(
            SargableBoundKind.Literal,
            op,
            columnPhysicalNumber,
            expressionText ?? LogicalPlanBuilder.FormatSyntaxBrief(syntax),
            ValueSyntax: syntax,
            LiteralConstant: literalConstant);

    public static SargableBoundSpec ParameterSlot(
        SargableBoundOperator op,
        int columnPhysicalNumber,
        int paramIndex,
        string paramName,
        int daoType,
        SyntaxNode? syntax = null) =>
        new(
            SargableBoundKind.ParameterSlot,
            op,
            columnPhysicalNumber,
            paramName,
            ValueSyntax: syntax,
            ParameterIndex: paramIndex,
            ParameterName: paramName,
            ParameterDaoType: daoType);

    public static SargableBoundSpec PureExpr(
        SargableBoundOperator op,
        int columnPhysicalNumber,
        SyntaxNode syntax,
        ExpressionProgram? boundExpression = null,
        string? expressionText = null,
        ExpressionProgram? compiledExpression = null) =>
        new(
            SargableBoundKind.PureExpression,
            op,
            columnPhysicalNumber,
            expressionText ?? LogicalPlanBuilder.FormatSyntaxBrief(syntax),
            ValueSyntax: syntax,
            PureExpression: boundExpression,
            CompiledExpression: compiledExpression ?? boundExpression);

    public string FormatCompact() => Kind switch
    {
        SargableBoundKind.ParameterSlot => $"{Operator}:param#{ParameterIndex}({ParameterName},dao={ParameterDaoType})",
        SargableBoundKind.Literal => $"{Operator}:lit({ExpressionText})",
        SargableBoundKind.PureExpression => $"{Operator}:expr({ExpressionText})",
        _ => $"{Operator}:{ExpressionText}",
    };
}

/// <summary>
/// Cache-safe structured equi-join key pair attached to join <see cref="PhysicalPlanNode"/>s by
/// <see cref="DpccpJoinEnumerator"/> so <see cref="Execution.PhysicalPlanBuilder"/> can instantiate live Family 3
/// join operators directly (Book v1.3 II-11 §33, Master Plan §5.3, Wave R7).
/// </summary>
public readonly record struct PhysicalEquiJoinKey(
    int LeftSlot,
    int LeftColumnPhysicalNumber,
    int LeftDerivedColumnIndex,
    int RightSlot,
    int RightColumnPhysicalNumber,
    int RightDerivedColumnIndex);

/// <summary>
/// Immutable cost-annotated node in a unified <see cref="PhysicalPlan"/> (Book v1.3 II-11 §§4, 32–33, W-14).
/// </summary>
public sealed record PhysicalPlanNode(
    int OperatorId,
    PhysicalOperatorKind Kind,
    string SegmentId,
    string SourceName,
    string Detail,
    SemanticContract Contract,
    PhysicalOrderProperty DeliveredOrder,
    double EstimatedRows,
    EstimatedOperationCounts EstimatedCounts,
    SqlCostBreakdown Cost,
    ImmutableArray<PhysicalPlanNode> Children,
    int? PhysicalIndexNumber = null,
    bool ReverseIndexTraversal = false,
    bool SortEliminated = false,
    IndexExtremaKind? ExtremaKind = null,
    int? ExtremaColumnPhysicalNumber = null,
    LogicalJoinKind? JoinKind = null,
    bool NullAwareAnti = false,
    int TopCount = 0,
    bool TopPercent = false,
    bool TopWithTies = false,
    ImmutableArray<SargableBoundSpec> SeekBounds = default,
    TupleSchema? OutputSchema = null,
    ExpressionProgram? PredicateProgram = null,
    ImmutableArray<ExpressionProgram> ProjectionPrograms = default,
    ImmutableArray<ComplexValueExpansion> ComplexExpansions = default,
    int SourceSlot = -1,
    ImmutableArray<int> OutputSlots = default,
    ImmutableArray<PhysicalEquiJoinKey> EquiJoinKeys = default,
    bool BuildRight = true,
    bool HasResidualJoinPredicates = false,
    int SubqueryIndex = -1,
    bool SubqueryIsTopLevelWhereConjunct = false,
    bool SubqueryIsNegated = false,
    bool HasSingleSlotLeafPredicate = false,
    bool PredicateCoversAllNodePredicates = false)
{
    public string FormatPlan()
    {
        var sb = new StringBuilder(256);
        FormatInto(sb, 0);
        return sb.ToString();
    }

    private void FormatInto(StringBuilder sb, int indent)
    {
        for (int i = 0; i < indent; i++)
        {
            sb.Append("  ");
        }
        sb.Append($"#{OperatorId} {Kind}({SourceName}");
        if (!string.IsNullOrEmpty(Detail))
        {
            sb.Append(": ").Append(Detail);
        }
        sb.Append($") [estRows={EstimatedRows:0.##}, cost={Cost.TotalNetCost:0.##}, order={DeliveredOrder.Describe()}");
        if (SortEliminated)
        {
            sb.Append(", sortEliminated");
        }
        sb.Append(']');
        sb.AppendLine();

        if (!Children.IsDefaultOrEmpty)
        {
            for (int i = 0; i < Children.Length; i++)
            {
                Children[i].FormatInto(sb, indent + 1);
            }
        }
    }

    /// <summary>Maps to <see cref="InstalledOperatorNode"/> for unified <c>K-PLAN</c> diagnostics.</summary>
    public InstalledOperatorNode ToInstalledOperatorNode() => new(
        OperatorId: OperatorId,
        SegmentId: SegmentId,
        Kind: MapPlanOperatorKind(Kind),
        ChosenImplementation: MapImplementationKind(Kind, SortEliminated),
        ChildOperatorIds: Children.IsDefaultOrEmpty ? [] : [.. Children.Select(static c => c.OperatorId)],
        SourceName: SourceName,
        Detail: Detail,
        PredictedCardinality: EstimatedRows,
        WasExecuted: false,
        WasReplacedByFallback: false,
        ActiveSegmentId: SegmentId);

    internal static PlanOperatorKind MapPlanOperatorKind(PhysicalOperatorKind kind) => kind switch
    {
        PhysicalOperatorKind.TableScan => PlanOperatorKind.TableScan,
        PhysicalOperatorKind.IndexSeek or PhysicalOperatorKind.MultiIndexSeek => PlanOperatorKind.IndexSeek,
        PhysicalOperatorKind.CoveringIndexScan or PhysicalOperatorKind.IndexOnlyExtrema => PlanOperatorKind.IndexScan,
        PhysicalOperatorKind.Filter => PlanOperatorKind.Filter,
        PhysicalOperatorKind.Project => PlanOperatorKind.Project,
        PhysicalOperatorKind.Sort => PlanOperatorKind.Sort,
        PhysicalOperatorKind.TopNHeap => PlanOperatorKind.Top,
        PhysicalOperatorKind.Aggregate => PlanOperatorKind.HashAggregate,
        PhysicalOperatorKind.Distinct => PlanOperatorKind.HashDistinct,
        PhysicalOperatorKind.NestedLoopJoin or PhysicalOperatorKind.IndexedNestedLoopJoin
            or PhysicalOperatorKind.GraceHashJoin or PhysicalOperatorKind.MergeJoin => PlanOperatorKind.Join,
        PhysicalOperatorKind.SetOp => PlanOperatorKind.Union,
        PhysicalOperatorKind.Crosstab => PlanOperatorKind.Crosstab,
        PhysicalOperatorKind.SubqueryApply => PlanOperatorKind.Subquery,
        PhysicalOperatorKind.ComplexUnnest => PlanOperatorKind.Project,
        _ => PlanOperatorKind.TableScan,
    };

    internal static PlanImplementationKind MapImplementationKind(PhysicalOperatorKind kind, bool sortEliminated) => kind switch
    {
        PhysicalOperatorKind.IndexSeek or PhysicalOperatorKind.MultiIndexSeek
            or PhysicalOperatorKind.CoveringIndexScan or PhysicalOperatorKind.IndexOnlyExtrema => PlanImplementationKind.IndexRange,
        PhysicalOperatorKind.GraceHashJoin => PlanImplementationKind.HashSpillable,
        PhysicalOperatorKind.Sort when sortEliminated => PlanImplementationKind.SortOmitted,
        _ => PlanImplementationKind.Serial,
    };
}

/// <summary>
/// Complete cost-selected physical query plan linked to its optimized logical plan, rewrite decisions,
/// workload profile, and immutable <see cref="InstalledPlanTemplate"/> for live <c>K-PLAN</c> inspection.
/// </summary>
public sealed class PhysicalPlan
{
    public PhysicalPlan(
        PhysicalPlanNode root,
        OptimizedLogicalPlan logicalPlan,
        WorkloadFamily workloadFamily,
        IReadOnlyList<RewriteDecision> allDecisions,
        long planGeneration = 1,
        string? bindingContextId = null)
    {
        Root = root;
        LogicalPlan = logicalPlan;
        CursorKind = logicalPlan.Plan.CursorKind;
        WorkloadFamily = workloadFamily;
        RewriteDecisions = allDecisions;
        PlanGeneration = planGeneration;
        BindingContextId = bindingContextId ?? $"sql:{logicalPlan.Plan.CursorKind}:{workloadFamily}";
        Template = BuildTemplate();
    }

    private PhysicalPlan(
        PhysicalPlanNode root,
        ResultKind cursorKind,
        WorkloadFamily workloadFamily,
        IReadOnlyList<RewriteDecision> allDecisions,
        long planGeneration,
        string bindingContextId,
        InstalledPlanTemplate template)
    {
        Root = root;
        LogicalPlan = null;
        CursorKind = cursorKind;
        WorkloadFamily = workloadFamily;
        RewriteDecisions = allDecisions;
        PlanGeneration = planGeneration;
        BindingContextId = bindingContextId;
        Template = template;
    }

    public PhysicalPlanNode Root { get; }
    public OptimizedLogicalPlan? LogicalPlan { get; }
    public ResultKind CursorKind { get; }
    public WorkloadFamily WorkloadFamily { get; }
    public IReadOnlyList<RewriteDecision> RewriteDecisions { get; }
    public long PlanGeneration { get; }
    public string BindingContextId { get; }
    public InstalledPlanTemplate Template { get; }

    public double TotalEstimatedCost => Root.Cost.TotalNetCost;

    internal static bool IsHostBoundProgram(ExpressionProgram? program) =>
        program is not null && (program.BoundHostFunctions.Count > 0 || program.HostContext is not null);

    /// <summary>
    /// Returns true if any node in this plan holds a host-bound <see cref="ExpressionProgram"/>
    /// (<see cref="ExpressionProgram.BoundHostFunctions"/> non-empty or <see cref="ExpressionProgram.HostContext"/>
    /// non-null) that pins host/VBA invoker leases and MUST NOT be cached across executions (Gate 4 B-2).
    /// </summary>
    public bool HasHostBoundPrograms()
    {
        foreach (PhysicalPlanNode node in EnumerateNodes())
        {
            if (IsHostBoundProgram(node.PredicateProgram))
            {
                return true;
            }
            if (!node.ProjectionPrograms.IsDefaultOrEmpty)
            {
                for (int i = 0; i < node.ProjectionPrograms.Length; i++)
                {
                    if (IsHostBoundProgram(node.ProjectionPrograms[i]))
                    {
                        return true;
                    }
                }
            }
            if (!node.SeekBounds.IsDefaultOrEmpty)
            {
                for (int i = 0; i < node.SeekBounds.Length; i++)
                {
                    if (IsHostBoundProgram(node.SeekBounds[i].CompiledExpression))
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Returns a cache-safe immutable copy detached from the transient <see cref="OptimizedLogicalPlan"/> /
    /// <see cref="BoundSelect"/> graph and stripping any transient <see cref="SargableBoundSpec.ValueSyntax"/> /
    /// <see cref="SargableBoundSpec.PureExpression"/> and host-bound <see cref="ExpressionProgram"/> references
    /// so cached plans never pin disposed query syntax, native BSTRs, or host invoker leases (Gate 4 M-2, B-2).
    /// </summary>
    public PhysicalPlan DetachForCache()
    {
        PhysicalPlanNode detachedRoot = DetachNodeForCache(Root);
        if (LogicalPlan is null && ReferenceEquals(detachedRoot, Root))
        {
            return this;
        }
        return new PhysicalPlan(detachedRoot, CursorKind, WorkloadFamily, RewriteDecisions, PlanGeneration, BindingContextId, Template);
    }

    private static PhysicalPlanNode DetachNodeForCache(PhysicalPlanNode node)
    {
        ImmutableArray<SargableBoundSpec> seekBounds = node.SeekBounds;
        bool boundsChanged = false;
        if (!seekBounds.IsDefaultOrEmpty)
        {
            for (int i = 0; i < seekBounds.Length; i++)
            {
                SargableBoundSpec b = seekBounds[i];
                if (b.ValueSyntax is not null || b.PureExpression is not null || IsHostBoundProgram(b.CompiledExpression))
                {
                    boundsChanged = true;
                    break;
                }
            }
            if (boundsChanged)
            {
                var stripped = ImmutableArray.CreateBuilder<SargableBoundSpec>(seekBounds.Length);
                for (int i = 0; i < seekBounds.Length; i++)
                {
                    SargableBoundSpec b = seekBounds[i];
                    bool hostBound = IsHostBoundProgram(b.CompiledExpression);
                    stripped.Add(b.ValueSyntax is null && b.PureExpression is null && !hostBound
                        ? b
                        : b with
                        {
                            ValueSyntax = null,
                            PureExpression = null,
                            CompiledExpression = hostBound ? null : b.CompiledExpression,
                        });
                }
                seekBounds = stripped.ToImmutable();
            }
        }

        ImmutableArray<PhysicalPlanNode> children = node.Children;
        bool childrenChanged = false;
        if (!children.IsDefaultOrEmpty)
        {
            ImmutableArray<PhysicalPlanNode>.Builder? rebuilt = null;
            for (int i = 0; i < children.Length; i++)
            {
                PhysicalPlanNode detachedChild = DetachNodeForCache(children[i]);
                if (!ReferenceEquals(detachedChild, children[i]))
                {
                    if (rebuilt is null)
                    {
                        rebuilt = ImmutableArray.CreateBuilder<PhysicalPlanNode>(children.Length);
                        for (int k = 0; k < i; k++)
                        {
                            rebuilt.Add(children[k]);
                        }
                    }
                    childrenChanged = true;
                }
                rebuilt?.Add(detachedChild);
            }
            if (rebuilt is not null)
            {
                children = rebuilt.ToImmutable();
            }
        }

        // Strip transient ComplexValueExpansion items that pin query-scoped expression programs,
        // and strip any host-bound ExpressionPrograms (Gate 4 B-2), while preserving pure immutable
        // OutputSchema, PredicateProgram, ProjectionPrograms, and cache-safe SargableBoundSpec payloads.
        bool complexChanged = !node.ComplexExpansions.IsDefaultOrEmpty;
        bool predHostBound = IsHostBoundProgram(node.PredicateProgram);
        bool projHostBound = false;
        if (!node.ProjectionPrograms.IsDefaultOrEmpty)
        {
            for (int i = 0; i < node.ProjectionPrograms.Length; i++)
            {
                if (IsHostBoundProgram(node.ProjectionPrograms[i]))
                {
                    projHostBound = true;
                    break;
                }
            }
        }

        return boundsChanged || childrenChanged || complexChanged || predHostBound || projHostBound
            ? node with
            {
                SeekBounds = seekBounds,
                Children = children,
                PredicateProgram = predHostBound ? null : node.PredicateProgram,
                HasSingleSlotLeafPredicate = !predHostBound && node.HasSingleSlotLeafPredicate,
                PredicateCoversAllNodePredicates = !predHostBound && node.PredicateCoversAllNodePredicates,
                ProjectionPrograms = projHostBound ? default : node.ProjectionPrograms,
                ComplexExpansions = complexChanged ? default : node.ComplexExpansions,
            }
            : node;
    }

    public string FormatPlan() => Root.FormatPlan();

    public IEnumerable<PhysicalPlanNode> EnumerateNodes()
    {
        var stack = new Stack<PhysicalPlanNode>();
        stack.Push(Root);
        while (stack.Count > 0)
        {
            PhysicalPlanNode current = stack.Pop();
            yield return current;
            if (!current.Children.IsDefaultOrEmpty)
            {
                for (int i = current.Children.Length - 1; i >= 0; i--)
                {
                    stack.Push(current.Children[i]);
                }
            }
        }
    }

    private InstalledPlanTemplate BuildTemplate()
    {
        var nodes = new List<InstalledOperatorNode>();
        var keyDescriptors = new List<string>();
        foreach (PhysicalPlanNode n in EnumerateNodes())
        {
            nodes.Add(n.ToInstalledOperatorNode());
            if (n.PhysicalIndexNumber is int idxNum)
            {
                keyDescriptors.Add($"{n.Kind}:{n.SourceName}.Idx#{idxNum}{(n.ReverseIndexTraversal ? ":DESC" : ":ASC")}");
            }
        }
        return new InstalledPlanTemplate(
            planGeneration: PlanGeneration,
            bindingContextId: BindingContextId,
            logicalDemandPolicy: $"{CursorKind}; {Root.Contract.FormatCompact()}",
            deliveredOrdering: Root.DeliveredOrder.Describe(),
            keyDescriptors: keyDescriptors,
            resourceCapabilities: $"Workload={WorkloadFamily}; Spillable=ExternalMergeSort,GraceHashJoin,TopNHeap",
            operatorGraph: nodes,
            rewriteDecisions: RewriteDecisions);
    }
}
