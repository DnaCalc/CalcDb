using System.Collections.Immutable;
using System.Text;

using CalcDb.Expressions;
using CalcDb.Format;

namespace CalcDb.Sql.Planning;

/// <summary>Reference to a specific column on a source slot in the logical plan.</summary>
public readonly record struct LogicalColumnRef(
    int SourceSlot,
    int ColumnOrdinal,
    int PhysicalNumber,
    string ColumnName,
    byte NativeTypeCode)
{
    public override string ToString() => $"s{SourceSlot}.{ColumnName}";
}

/// <summary>
/// One normalized CNF conjunct predicate in the logical IR (W-14 Phase 1, II-11 §34).
/// Preserves the original <see cref="SyntaxNode"/> (or synthesized transitive expression) alongside
/// its <see cref="EffectClass"/>, referenced slots/columns, and constant-folding state.
/// </summary>
public sealed record LogicalPredicate(
    SyntaxNode Syntax,
    string ExpressionText,
    ImmutableHashSet<int> ReferencedSlots,
    ImmutableHashSet<LogicalColumnRef> ReferencedColumns,
    EffectClass Effect,
    bool IsSynthesized = false,
    bool? ConstantTruthValue = null)
{
    public bool IsAlwaysTrue => ConstantTruthValue == true;
    public bool IsAlwaysFalse => ConstantTruthValue == false;
    public bool IsPureTotal => Effect == EffectClass.PureTotal;
}

/// <summary>Logical join operator kinds (W-14 Phase 1, II-11 §§3, 33–34).</summary>
public enum LogicalJoinKind : byte
{
    Inner = 0,
    Left = 1,
    Right = 2,
    Semi = 3,
    Anti = 4,
    Cross = 5,
}

/// <summary>One projected output item in <see cref="LogicalProject"/>.</summary>
public sealed record LogicalProjection(
    int OutputIndex,
    string Name,
    ResultColumn Column,
    EffectClass Effect,
    ImmutableHashSet<LogicalColumnRef> ReferencedColumns,
    bool IsPruned = false);

/// <summary>One aggregate function item in <see cref="LogicalAggregate"/>.</summary>
public sealed record LogicalAggregateItem(
    int Index,
    string KindName,
    string ArgumentText,
    bool IsOrderSensitive,
    EffectClass Effect,
    ImmutableHashSet<LogicalColumnRef> ReferencedColumns,
    int SourceSlot = -1,
    int SourceColumnPhysicalNumber = -1);

/// <summary>
/// Base class for all immutable nodes in the unified W-14 logical plan IR (Book v1.3 I-11, II-11 §§3, 32–34).
/// Every node carries an explicit <see cref="SemanticContract"/> and deterministic <see cref="FormatPlan"/> rendering.
/// </summary>
public abstract record LogicalNode(
    int NodeId,
    SemanticContract Contract,
    ImmutableHashSet<int> OutputSlots)
{
    public abstract string OperatorName { get; }
    public abstract IReadOnlyList<LogicalNode> Children { get; }
    public abstract string FormatHeader();

    /// <summary>Renders a deterministic, stable multi-line tree representation of this subtree.</summary>
    public string FormatPlan()
    {
        var sb = new StringBuilder(256);
        FormatInto(sb, indent: 0);
        return sb.ToString();
    }

    internal void FormatInto(StringBuilder sb, int indent)
    {
        for (int i = 0; i < indent; i++)
        {
            sb.Append("  ");
        }
        sb.Append(FormatHeader());
        sb.Append(" [");
        sb.Append(Contract.FormatCompact());
        sb.Append(']');
        sb.AppendLine();

        IReadOnlyList<LogicalNode> kids = Children;
        for (int i = 0; i < kids.Count; i++)
        {
            kids[i].FormatInto(sb, indent + 1);
        }
    }
}

/// <summary>Base-table scan leaf node.</summary>
public sealed record LogicalScan(
    int NodeId,
    SemanticContract Contract,
    int SourceSlot,
    string ScopeName,
    string TableName,
    TableDefinition Table,
    ImmutableHashSet<int> RequiredColumnOrdinals,
    ImmutableArray<LogicalPredicate> PushedPredicates,
    bool IsSystemTable = false)
    : LogicalNode(NodeId, Contract, ImmutableHashSet.Create(SourceSlot))
{
    public override string OperatorName => "Scan";
    public override IReadOnlyList<LogicalNode> Children => [];

    public override string FormatHeader()
    {
        string alias = string.Equals(ScopeName, TableName, StringComparison.OrdinalIgnoreCase)
            ? TableName
            : $"{TableName} AS {ScopeName}";
        string cols = RequiredColumnOrdinals.Count == 0
            ? "cols=*"
            : $"cols={RequiredColumnOrdinals.Count}/{Table.Columns.Count}";
        string preds = PushedPredicates.IsDefaultOrEmpty
            ? ""
            : $", pushed=[{string.Join(" AND ", PushedPredicates.Select(static p => p.ExpressionText))}]";
        return $"Scan(s{SourceSlot}:{alias}, {cols}{preds})";
    }
}

/// <summary>No-FROM constant single-row source (<c>SELECT 1 + 1</c>).</summary>
public sealed record LogicalValues(
    int NodeId,
    SemanticContract Contract,
    int RowCount = 1)
    : LogicalNode(NodeId, Contract, ImmutableHashSet<int>.Empty)
{
    public override string OperatorName => "Values";
    public override IReadOnlyList<LogicalNode> Children => [];
    public override string FormatHeader() => $"Values(rows={RowCount})";
}

/// <summary>Scope wrapper for a FROM derived table or expanded saved view.</summary>
public sealed record LogicalDerivedScope(
    int NodeId,
    SemanticContract Contract,
    int SourceSlot,
    string ScopeName,
    string? SavedQueryName,
    LogicalNode Child,
    BoundSelect InnerBoundSelect)
    : LogicalNode(NodeId, Contract, ImmutableHashSet.Create(SourceSlot))
{
    public override string OperatorName => "DerivedScope";
    public override IReadOnlyList<LogicalNode> Children => [Child];

    public override string FormatHeader()
    {
        string label = SavedQueryName is not null
            ? $"view:{SavedQueryName} AS {ScopeName}"
            : string.IsNullOrEmpty(ScopeName) ? "(derived)" : ScopeName;
        return $"DerivedScope(s{SourceSlot}:{label})";
    }
}

/// <summary>Relational selection (WHERE / HAVING) carrying CNF predicates.</summary>
public sealed record LogicalFilter(
    int NodeId,
    SemanticContract Contract,
    LogicalNode Child,
    ImmutableArray<LogicalPredicate> Predicates,
    bool IsHaving = false,
    bool IsHavingPreFilter = false)
    : LogicalNode(NodeId, Contract, Child.OutputSlots)
{
    public override string OperatorName => IsHaving ? "HavingFilter" : (IsHavingPreFilter ? "HavingPreFilter" : "Filter");
    public override IReadOnlyList<LogicalNode> Children => [Child];

    public override string FormatHeader()
    {
        string exprs = Predicates.IsDefaultOrEmpty
            ? "<empty>"
            : string.Join(" AND ", Predicates.Select(static p => p.ExpressionText));
        return $"{OperatorName}({exprs})";
    }
}

/// <summary>Projection node with per-item pruning and effect metadata.</summary>
public sealed record LogicalProject(
    int NodeId,
    SemanticContract Contract,
    LogicalNode Child,
    ImmutableArray<LogicalProjection> Projections)
    : LogicalNode(NodeId, Contract, Child.OutputSlots)
{
    public override string OperatorName => "Project";
    public override IReadOnlyList<LogicalNode> Children => [Child];

    public override string FormatHeader()
    {
        string items = string.Join(", ", Projections.Select(static p => p.IsPruned ? $"~{p.Name}" : p.Name));
        return $"Project({items})";
    }
}

/// <summary>
/// Relational join node supporting Inner, Left, Right, Semi, Anti (3VL null-aware), and Cross.
/// When <see cref="IsSubqueryJoin"/> is true (unnested from <see cref="LogicalSubqueryApply"/>),
/// <see cref="Right"/> belongs to its own nested <see cref="RightSubqueryBound"/> scope, so
/// <see cref="LogicalNode.OutputSlots"/> retains strictly <see cref="Left"/>'s outer slots without slot collisions.
/// </summary>
public sealed record LogicalJoin(
    int NodeId,
    SemanticContract Contract,
    LogicalJoinKind Kind,
    LogicalNode Left,
    LogicalNode Right,
    ImmutableArray<LogicalPredicate> JoinPredicates,
    bool ReducedFromOuter = false,
    bool NullAwareAnti = false,
    bool InnerKeyProvablyNotNull = false,
    bool IsSubqueryJoin = false,
    bool CoalesceCountToZero = false,
    BoundSelect? RightSubqueryBound = null)
    : LogicalNode(NodeId, Contract, IsSubqueryJoin ? Left.OutputSlots : Left.OutputSlots.Union(Right.OutputSlots))
{
    public override string OperatorName => "Join";
    public override IReadOnlyList<LogicalNode> Children => [Left, Right];

    public override string FormatHeader()
    {
        string flags = "";
        if (ReducedFromOuter)
        {
            flags += ", reducedFromOuter";
        }
        if (IsSubqueryJoin)
        {
            flags += ", unnestedSubquery";
        }
        if (CoalesceCountToZero)
        {
            flags += ", coalesceCount0";
        }
        if (NullAwareAnti)
        {
            flags += InnerKeyProvablyNotNull ? ", nullAwareAnti(notNull)" : ", nullAwareAnti(3VL)";
        }
        string cond = JoinPredicates.IsDefaultOrEmpty
            ? ""
            : $" ON {string.Join(" AND ", JoinPredicates.Select(static p => p.ExpressionText))}";
        return $"Join({Kind}{flags}{cond})";
    }
}

/// <summary>Grouping and aggregation node (GROUP BY / scalar aggregates).</summary>
public sealed record LogicalAggregate(
    int NodeId,
    SemanticContract Contract,
    LogicalNode Child,
    ImmutableArray<string> GroupKeyTexts,
    ImmutableArray<LogicalAggregateItem> Aggregates,
    bool HasExplicitGroupBy)
    : LogicalNode(NodeId, Contract, Child.OutputSlots)
{
    public override string OperatorName => "Aggregate";
    public override IReadOnlyList<LogicalNode> Children => [Child];

    public override string FormatHeader()
    {
        string keys = GroupKeyTexts.IsDefaultOrEmpty ? "" : $"keys=[{string.Join(", ", GroupKeyTexts)}]";
        string aggs = Aggregates.IsDefaultOrEmpty
            ? ""
            : $"aggs=[{string.Join(", ", Aggregates.Select(static a => $"{a.KindName}({a.ArgumentText})"))}]";
        string sep = keys.Length > 0 && aggs.Length > 0 ? ", " : "";
        return $"Aggregate({keys}{sep}{aggs})";
    }
}

/// <summary>Duplicate elimination node (<c>DISTINCT</c> or <c>DISTINCTROW</c>).</summary>
public sealed record LogicalDistinct(
    int NodeId,
    SemanticContract Contract,
    LogicalNode Child,
    bool IsDistinctRow)
    : LogicalNode(NodeId, Contract, Child.OutputSlots)
{
    public override string OperatorName => IsDistinctRow ? "DistinctRow" : "Distinct";
    public override IReadOnlyList<LogicalNode> Children => [Child];
    public override string FormatHeader() => OperatorName;
}

/// <summary>Explicit ordering node (<c>ORDER BY</c>).</summary>
public sealed record LogicalSort(
    int NodeId,
    SemanticContract Contract,
    LogicalNode Child,
    ImmutableArray<OrderKeyRequirement> Keys)
    : LogicalNode(NodeId, Contract, Child.OutputSlots)
{
    public override string OperatorName => "Sort";
    public override IReadOnlyList<LogicalNode> Children => [Child];

    public override string FormatHeader() =>
        $"Sort({string.Join(", ", Keys.Select(static k => k.Descending ? $"{k.ExpressionText} DESC" : k.ExpressionText))})";
}

/// <summary>Access <c>TOP n [PERCENT]</c> cutoff node (always preserving Access <c>WITH TIES</c> semantics on <c>ORDER BY</c>).</summary>
public sealed record LogicalTop(
    int NodeId,
    SemanticContract Contract,
    LogicalNode Child,
    double Count,
    bool Percent,
    bool WithTies,
    ImmutableArray<OrderKeyRequirement> OrderKeys)
    : LogicalNode(NodeId, Contract, Child.OutputSlots)
{
    public override string OperatorName => "Top";
    public override IReadOnlyList<LogicalNode> Children => [Child];

    public override string FormatHeader() =>
        $"Top({Count}{(Percent ? " PERCENT" : "")}{(WithTies ? " WITH TIES" : "")})";
}

/// <summary>Set operation node (<c>UNION</c> / <c>UNION ALL</c>).</summary>
public sealed record LogicalSetOp(
    int NodeId,
    SemanticContract Contract,
    ImmutableArray<LogicalNode> Arms,
    ImmutableArray<bool> ArmIsUnionAll,
    ImmutableArray<BoundSelect> ArmBoundSelects)
    : LogicalNode(NodeId, Contract, ImmutableHashSet<int>.Empty)
{
    public override string OperatorName => "SetOp";
    public override IReadOnlyList<LogicalNode> Children => Arms;

    public override string FormatHeader()
    {
        bool allUnionAll = !ArmIsUnionAll.IsDefaultOrEmpty && ArmIsUnionAll.All(static b => b);
        bool allDistinct = !ArmIsUnionAll.IsDefaultOrEmpty && ArmIsUnionAll.All(static b => !b);
        string kind = allUnionAll ? "UNION ALL" : allDistinct ? "UNION" : "UNION MIXED";
        return $"SetOp({kind}, arms={Arms.Length})";
    }
}

/// <summary>Correlated or uncorrelated subquery apply node (candidate for unnesting in <see cref="LogicalOptimizer"/>).</summary>
public sealed record LogicalSubqueryApply(
    int NodeId,
    SemanticContract Contract,
    LogicalNode Child,
    LogicalNode SubqueryPlan,
    BoundSelect SubqueryBoundSelect,
    int SubqueryIndex,
    string SubqueryKindName,
    bool IsCorrelated,
    ImmutableHashSet<int> CorrelatedOuterSlots,
    bool IsTopLevelWhereConjunct = false,
    bool IsNegated = false,
    EffectClass OuterLhsEffect = EffectClass.PureTotal)
    : LogicalNode(NodeId, Contract, Child.OutputSlots)
{
    public override string OperatorName => "SubqueryApply";
    public override IReadOnlyList<LogicalNode> Children => [Child, SubqueryPlan];

    public override string FormatHeader() =>
        $"SubqueryApply(#{SubqueryIndex}, {SubqueryKindName}{(IsCorrelated ? ", correlated" : ", uncorrelated")}{(IsTopLevelWhereConjunct ? ", whereConjunct" : "")}{(IsNegated ? ", negated" : "")})";
}

/// <summary>Access <c>TRANSFORM ... PIVOT</c> crosstab operator.</summary>
public sealed record LogicalCrosstab(
    int NodeId,
    SemanticContract Contract,
    LogicalNode Child,
    int RowHeadingCount,
    int PivotInCount,
    bool IsFixedHeadings)
    : LogicalNode(NodeId, Contract, Child.OutputSlots)
{
    public override string OperatorName => "Crosstab";
    public override IReadOnlyList<LogicalNode> Children => [Child];

    public override string FormatHeader() =>
        $"Crosstab(rowHeadings={RowHeadingCount}, {(IsFixedHeadings ? $"fixedPivotIn={PivotInCount}" : "dynamicPivot")})";
}

/// <summary>
/// Immutable root container for a lowered (or optimized) logical query plan (W-14 Phase 1).
/// </summary>
public sealed record LogicalPlan(
    LogicalNode Root,
    BoundSelect BoundSelect,
    ResultKind CursorKind,
    int NextNodeId)
{
    public SemanticContract RootContract => Root.Contract;

    public string FormatPlan() => Root.FormatPlan();

    /// <summary>Enumerates all nodes in deterministic pre-order traversal.</summary>
    public IEnumerable<LogicalNode> EnumerateNodes()
    {
        var stack = new Stack<LogicalNode>();
        stack.Push(Root);
        while (stack.Count > 0)
        {
            LogicalNode current = stack.Pop();
            yield return current;
            IReadOnlyList<LogicalNode> kids = current.Children;
            for (int i = kids.Count - 1; i >= 0; i--)
            {
                stack.Push(kids[i]);
            }
        }
    }
}
