using System.Collections.Immutable;
using System.Text;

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
}

/// <summary>Kind of index-only extrema resolved without reading base data pages (II-11 §33, W-14 Phase 2).</summary>
public enum IndexExtremaKind : byte
{
    Min = 0,
    Max = 1,
    CountStar = 2,
}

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
    bool TopWithTies = false)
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

    /// <summary>
    /// Returns a cache-safe immutable copy detached from the transient <see cref="OptimizedLogicalPlan"/> /
    /// <see cref="BoundSelect"/> graph so cached plans never pin disposed query syntax or expressions (Gate 4 M-2).
    /// </summary>
    public PhysicalPlan DetachForCache() =>
        LogicalPlan is null
            ? this
            : new PhysicalPlan(Root, CursorKind, WorkloadFamily, RewriteDecisions, PlanGeneration, BindingContextId, Template);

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
