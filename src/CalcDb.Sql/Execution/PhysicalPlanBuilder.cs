using System.Collections.Immutable;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Spill;
using CalcDb.Values;

namespace CalcDb.Sql.Execution;

/// <summary>Summary metadata describing an instantiated Family 1 / Family 2 <see cref="IPhysicalOperator"/> pipeline.</summary>
public readonly record struct Family1PipelineInfo(
    PhysicalOperatorKind LeafKind,
    bool UsesIndexSeek,
    bool UsesCoveringIndexScan,
    bool UsesIndexOnlyExtrema,
    bool UsesComplexUnnest,
    bool MaterializesOutputRows,
    int? PhysicalIndexNumber,
    string SourceTableName,
    bool UsesStreamDistinct = false,
    bool UsesStreamAggregate = false,
    bool UsesTopNHeap = false,
    bool UsesJoin = false,
    bool UsesDerivedScope = false,
    bool UsesSetOp = false,
    bool UsesCrosstab = false,
    bool UsesSubqueryApply = false);

/// <summary>
/// Compiles and instantiates live executable Family 1 + Family 2 <see cref="IPhysicalOperator"/> trees from an
/// executable <see cref="PhysicalPlanNode"/> (<c>TableScan</c>, <c>IndexSeek</c>, <c>MultiIndexSeek</c>,
/// <c>CoveringIndexScan</c>, <c>IndexOnlyExtrema</c>, <c>ComplexUnnest</c>, <c>Filter</c>, <c>Project</c>,
/// <c>Sort</c>, <c>TopNHeap</c>, <c>Distinct</c> [<see cref="HashDistinctOp"/> / <see cref="StreamDistinctOp"/>],
/// and <c>Aggregate</c> [<see cref="HashAggregateOp"/> / <see cref="StreamAggregateOp"/>]; Master Plan §§5.3–5.4).
/// </summary>
public static class PhysicalPlanBuilder
{
    /// <summary>
    /// Returns true if <paramref name="root"/> consists solely of Family 1 physical operators.
    /// </summary>
    public static bool IsFamily1PlanTree(PhysicalPlanNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        switch (root.Kind)
        {
            case PhysicalOperatorKind.TableScan:
            case PhysicalOperatorKind.IndexSeek:
            case PhysicalOperatorKind.MultiIndexSeek:
            case PhysicalOperatorKind.CoveringIndexScan:
            case PhysicalOperatorKind.IndexOnlyExtrema:
                return root.Children.IsDefaultOrEmpty;

            case PhysicalOperatorKind.Filter:
            case PhysicalOperatorKind.Project:
            case PhysicalOperatorKind.ComplexUnnest:
                return !root.Children.IsDefaultOrEmpty
                    && root.Children.Length == 1
                    && IsFamily1PlanTree(root.Children[0]);

            default:
                return false;
        }
    }

    /// <summary>
    /// Returns true if <paramref name="root"/> consists solely of Family 1 and Family 2 physical operators
    /// (<c>Sort</c>, <c>TopNHeap</c>, <c>Distinct</c>, <c>Aggregate</c> over Family 1 scans/filters/projections).
    /// </summary>
    public static bool IsFamily1Or2PlanTree(PhysicalPlanNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        switch (root.Kind)
        {
            case PhysicalOperatorKind.TableScan:
            case PhysicalOperatorKind.IndexSeek:
            case PhysicalOperatorKind.MultiIndexSeek:
            case PhysicalOperatorKind.CoveringIndexScan:
            case PhysicalOperatorKind.IndexOnlyExtrema:
                return root.Children.IsDefaultOrEmpty;

            case PhysicalOperatorKind.Filter:
            case PhysicalOperatorKind.Project:
            case PhysicalOperatorKind.ComplexUnnest:
            case PhysicalOperatorKind.Sort:
            case PhysicalOperatorKind.TopNHeap:
            case PhysicalOperatorKind.Distinct:
            case PhysicalOperatorKind.Aggregate:
                return !root.Children.IsDefaultOrEmpty
                    && root.Children.Length == 1
                    && IsFamily1Or2PlanTree(root.Children[0]);

            default:
                return false;
        }
    }

    /// <summary>
    /// Attempts to instantiate a live <see cref="IPhysicalOperator"/> tree from a Family 1 <see cref="PhysicalPlanNode"/>.
    /// When <paramref name="includeProjectOp"/> is <see langword="false"/>, skips the top-level <see cref="ProjectOp"/>
    /// so <see cref="SelectCursor"/> can preserve lazy per-column <c>EXPR-STAGE</c> evaluation on non-covering scans.
    /// </summary>
    public static bool TryBuildFamily1(
        PhysicalPlanNode root,
        BoundSelect bound,
        ISqlDatabase database,
        out IPhysicalOperator? operatorRoot,
        out Family1PipelineInfo info,
        RowReader? sharedReader = null,
        int?[]? effectiveFieldTypes = null,
        bool includeProjectOp = true) =>
        TryBuildCore(
            root,
            bound,
            database,
            allowFamily2: false,
            out operatorRoot,
            out info,
            sharedReader,
            effectiveFieldTypes,
            includeProjectOp);

    /// <summary>
    /// Attempts to instantiate a live <see cref="IPhysicalOperator"/> tree from a Family 1 or Family 2
    /// <see cref="PhysicalPlanNode"/> (choosing <see cref="StreamDistinctOp"/> / <see cref="StreamAggregateOp"/> when
    /// the child's <see cref="PhysicalPlanNode.DeliveredOrder"/> satisfies grouping/distinct keys).
    /// </summary>
    public static bool TryBuildFamily1Or2(
        PhysicalPlanNode root,
        BoundSelect bound,
        ISqlDatabase database,
        out IPhysicalOperator? operatorRoot,
        out Family1PipelineInfo info,
        RowReader? sharedReader = null,
        int?[]? effectiveFieldTypes = null,
        bool includeProjectOp = true) =>
        TryBuildCore(
            root,
            bound,
            database,
            allowFamily2: true,
            out operatorRoot,
            out info,
            sharedReader,
            effectiveFieldTypes,
            includeProjectOp);

    /// <summary>
    /// Returns true if <paramref name="root"/> consists solely of Family 1, Family 2, and Family 3 physical operators
    /// (<c>TableScan</c>, <c>IndexSeek</c>, <c>MultiIndexSeek</c>, <c>CoveringIndexScan</c>, <c>IndexOnlyExtrema</c>,
    /// <c>ComplexUnnest</c>, <c>Filter</c>, <c>Project</c>, <c>Sort</c>, <c>TopNHeap</c>, <c>Distinct</c>,
    /// <c>Aggregate</c>, <c>DerivedScope</c>, <c>NestedLoopJoin</c>, <c>IndexedNestedLoopJoin</c>,
    /// <c>GraceHashJoin</c>, and <c>MergeJoin</c>; Master Plan §§5.3–5.4, Wave R7).
    /// </summary>
    public static bool IsFamily1To3PlanTree(PhysicalPlanNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        switch (root.Kind)
        {
            case PhysicalOperatorKind.TableScan:
            case PhysicalOperatorKind.IndexSeek:
            case PhysicalOperatorKind.MultiIndexSeek:
            case PhysicalOperatorKind.CoveringIndexScan:
            case PhysicalOperatorKind.IndexOnlyExtrema:
                return root.Children.IsDefaultOrEmpty;

            case PhysicalOperatorKind.DerivedScope:
                // DerivedScope delegates its inner BoundSelect recursively via DerivedScopeOp (supporting any valid inner query).
                return !root.Children.IsDefaultOrEmpty && root.Children.Length == 1;

            case PhysicalOperatorKind.Filter:
            case PhysicalOperatorKind.Project:
            case PhysicalOperatorKind.ComplexUnnest:
            case PhysicalOperatorKind.Sort:
            case PhysicalOperatorKind.TopNHeap:
            case PhysicalOperatorKind.Distinct:
            case PhysicalOperatorKind.Aggregate:
                return !root.Children.IsDefaultOrEmpty
                    && root.Children.Length == 1
                    && IsFamily1To3PlanTree(root.Children[0]);

            case PhysicalOperatorKind.NestedLoopJoin:
            case PhysicalOperatorKind.IndexedNestedLoopJoin:
            case PhysicalOperatorKind.GraceHashJoin:
            case PhysicalOperatorKind.MergeJoin:
                return !root.Children.IsDefaultOrEmpty
                    && root.Children.Length == 2
                    && IsFamily1To3PlanTree(root.Children[0])
                    && IsFamily1To3PlanTree(root.Children[1]);

            default:
                return false;
        }
    }

    /// <summary>
    /// Attempts to instantiate a live <see cref="IPhysicalOperator"/> tree from a Family 1, Family 2, or Family 3
    /// <see cref="PhysicalPlanNode"/> (Wave R7).
    /// </summary>
    public static bool TryBuildFamily1To3(
        PhysicalPlanNode root,
        BoundSelect bound,
        ISqlDatabase database,
        out IPhysicalOperator? operatorRoot,
        out Family1PipelineInfo info,
        RowReader? sharedReader = null,
        int?[]? effectiveFieldTypes = null,
        bool includeProjectOp = true)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(bound);
        ArgumentNullException.ThrowIfNull(database);

        if (IsFamily1Or2PlanTree(root) && bound.Sources.Count == 1 && bound.Sources[0].Subquery is null)
        {
            return TryBuildFamily1Or2(root, bound, database, out operatorRoot, out info, sharedReader, effectiveFieldTypes, includeProjectOp);
        }

        operatorRoot = null;
        info = default;
        if (!IsFamily1To3PlanTree(root))
        {
            return false;
        }

        // Single-source DerivedScope root (standalone execution)
        if (root.Kind == PhysicalOperatorKind.DerivedScope
            && bound.Sources.Count == 1
            && bound.Sources[0].Subquery is { } singleSub)
        {
            operatorRoot = new DerivedScopeOp(
                root,
                singleSub,
                sourceSlot: 0,
                referencedColumns: bound.Sources[0].ReferencedColumns,
                materializeAllAtOpen: true);
            info = new Family1PipelineInfo(
                LeafKind: PhysicalOperatorKind.DerivedScope,
                UsesIndexSeek: false,
                UsesCoveringIndexScan: false,
                UsesIndexOnlyExtrema: false,
                UsesComplexUnnest: false,
                MaterializesOutputRows: true,
                PhysicalIndexNumber: null,
                SourceTableName: bound.Sources[0].ScopeName,
                UsesDerivedScope: true);
            return true;
        }

        // Multi-table Family 3 join subtree root (standalone execution)
        if (root.Kind is PhysicalOperatorKind.NestedLoopJoin
            or PhysicalOperatorKind.IndexedNestedLoopJoin
            or PhysicalOperatorKind.GraceHashJoin
            or PhysicalOperatorKind.MergeJoin)
        {
            var readers = new RowReader?[bound.Sources.Count];
            var joinedDerived = bound.Sources.Any(static s => s.Subquery is not null)
                ? new List<NativeVariant[]>?[bound.Sources.Count]
                : null;
            var joinedDerivedOrdered = joinedDerived is not null ? new bool[bound.Sources.Count] : null;
            bool openedOk = true;
            for (int s = 0; s < readers.Length; s++)
            {
                if (bound.Sources[s].Subquery is not null) continue;
                RowReader? rdr = database.OpenRows(bound.Sources[s].Table, out _);
                if (rdr is null)
                {
                    openedOk = false;
                    break;
                }
                readers[s] = rdr;
            }
            if (!openedOk)
            {
                for (int s = 0; s < readers.Length; s++) readers[s]?.Dispose();
                return false;
            }

            if (!TryBuildJoinSubtree(
                root,
                bound,
                database,
                readers,
                joinedDerived,
                joinedDerivedOrdered,
                host: null,
                out IPhysicalOperator? joinOp,
                out List<IPhysicalOperator>? liveJoinOps,
                out _,
                out bool usedDerived))
            {
                for (int s = 0; s < readers.Length; s++) readers[s]?.Dispose();
                return false;
            }

            // Wrap in an owning operator that disposes standalone RowReaders and derived buffers when closed.
            operatorRoot = new OwnedJoinResourcesOp(joinOp!, readers, joinedDerived);
            info = new Family1PipelineInfo(
                LeafKind: root.Kind,
                UsesIndexSeek: liveJoinOps!.Any(static o => o is IndexedNestedLoopJoinOp),
                UsesCoveringIndexScan: false,
                UsesIndexOnlyExtrema: false,
                UsesComplexUnnest: false,
                MaterializesOutputRows: false,
                PhysicalIndexNumber: root.PhysicalIndexNumber,
                SourceTableName: root.SourceName,
                UsesJoin: true,
                UsesDerivedScope: usedDerived);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true if <paramref name="root"/> consists solely of Family 1, Family 2, Family 3, and Family 4 physical
    /// operators (<c>SetOp</c>, <c>Crosstab</c>, <c>SubqueryApply</c>, <c>Values</c>, plus all Family 1–3 operators;
    /// Master Plan §§5.3–5.4, Wave R8).
    /// </summary>
    public static bool IsFamily1To4PlanTree(PhysicalPlanNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        switch (root.Kind)
        {
            case PhysicalOperatorKind.TableScan:
            case PhysicalOperatorKind.IndexSeek:
            case PhysicalOperatorKind.MultiIndexSeek:
            case PhysicalOperatorKind.CoveringIndexScan:
            case PhysicalOperatorKind.IndexOnlyExtrema:
            case PhysicalOperatorKind.Values:
                return root.Children.IsDefaultOrEmpty;

            case PhysicalOperatorKind.DerivedScope:
                return !root.Children.IsDefaultOrEmpty && root.Children.Length == 1;

            case PhysicalOperatorKind.SetOp:
                if (root.Children.IsDefaultOrEmpty)
                {
                    return false;
                }
                for (int i = 0; i < root.Children.Length; i++)
                {
                    if (!IsFamily1To4PlanTree(root.Children[i]))
                    {
                        return false;
                    }
                }
                return true;

            case PhysicalOperatorKind.Crosstab:
                return !root.Children.IsDefaultOrEmpty
                    && root.Children.Length == 1
                    && IsFamily1To4PlanTree(root.Children[0]);

            case PhysicalOperatorKind.SubqueryApply:
                return !root.Children.IsDefaultOrEmpty
                    && root.Children.Length == 2
                    && IsFamily1To4PlanTree(root.Children[0])
                    && IsFamily1To4PlanTree(root.Children[1]);

            case PhysicalOperatorKind.Filter:
            case PhysicalOperatorKind.Project:
            case PhysicalOperatorKind.ComplexUnnest:
            case PhysicalOperatorKind.Sort:
            case PhysicalOperatorKind.TopNHeap:
            case PhysicalOperatorKind.Distinct:
            case PhysicalOperatorKind.Aggregate:
                return !root.Children.IsDefaultOrEmpty
                    && root.Children.Length == 1
                    && IsFamily1To4PlanTree(root.Children[0]);

            case PhysicalOperatorKind.NestedLoopJoin:
            case PhysicalOperatorKind.IndexedNestedLoopJoin:
            case PhysicalOperatorKind.GraceHashJoin:
            case PhysicalOperatorKind.MergeJoin:
                return !root.Children.IsDefaultOrEmpty
                    && root.Children.Length == 2
                    && IsFamily1To4PlanTree(root.Children[0])
                    && IsFamily1To4PlanTree(root.Children[1]);

            default:
                return false;
        }
    }

    /// <summary>
    /// Attempts to instantiate a live <see cref="IPhysicalOperator"/> tree from a Family 1, Family 2, Family 3, or
    /// Family 4 <see cref="PhysicalPlanNode"/> (<see cref="SetOp"/>, <see cref="CrosstabOp"/>,
    /// <see cref="SubqueryApplyOp"/>; Wave R8).
    /// </summary>
    public static bool TryBuildFamily1To4(
        PhysicalPlanNode root,
        BoundSelect bound,
        ISqlDatabase database,
        out IPhysicalOperator? operatorRoot,
        out Family1PipelineInfo info,
        RowReader? sharedReader = null,
        int?[]? effectiveFieldTypes = null,
        bool includeProjectOp = true)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(bound);
        ArgumentNullException.ThrowIfNull(database);

        if (IsFamily1To3PlanTree(root)
            && TryBuildFamily1To3(root, bound, database, out operatorRoot, out info, sharedReader, effectiveFieldTypes, includeProjectOp))
        {
            return true;
        }

        operatorRoot = null;
        info = default;
        if (!IsFamily1To4PlanTree(root))
        {
            return false;
        }

        // UNION / UNION ALL (SetOp at root or beneath Sort/Top/Project)
        if (bound.IsUnion && FindNodeKind(root, PhysicalOperatorKind.SetOp) is { } setNode)
        {
            operatorRoot = new SetOp(setNode, bound);
            info = new Family1PipelineInfo(
                LeafKind: PhysicalOperatorKind.SetOp,
                UsesIndexSeek: false,
                UsesCoveringIndexScan: false,
                UsesIndexOnlyExtrema: false,
                UsesComplexUnnest: false,
                MaterializesOutputRows: true,
                PhysicalIndexNumber: null,
                SourceTableName: setNode.SourceName,
                UsesSetOp: true);
            return true;
        }

        // TRANSFORM ... PIVOT (Crosstab at root or beneath Sort/Project)
        if (bound.IsCrosstab && FindNodeKind(root, PhysicalOperatorKind.Crosstab) is { } xtabNode)
        {
            operatorRoot = new CrosstabOp(xtabNode, bound);
            info = new Family1PipelineInfo(
                LeafKind: PhysicalOperatorKind.Crosstab,
                UsesIndexSeek: false,
                UsesCoveringIndexScan: false,
                UsesIndexOnlyExtrema: false,
                UsesComplexUnnest: false,
                MaterializesOutputRows: true,
                PhysicalIndexNumber: null,
                SourceTableName: xtabNode.SourceName,
                UsesCrosstab: true);
            return true;
        }

        // Single-table plan containing SubqueryApply
        if (bound.Sources.Count == 1
            && bound.Sources[0].Subquery is null
            && bound.Sources[0].Table is { } table
            && bound.Subqueries.Count > 0)
        {
            var state = new BuildState { LeafKind = PhysicalOperatorKind.TableScan };
            IPhysicalOperator? built = BuildNode(
                root,
                bound,
                table,
                sharedReader,
                effectiveFieldTypes,
                includeProjectOp,
                allowFamily2: true,
                ref state);
            if (built is not null)
            {
                operatorRoot = built;
                info = new Family1PipelineInfo(
                    LeafKind: state.LeafKind,
                    UsesIndexSeek: state.UsesIndexSeek,
                    UsesCoveringIndexScan: state.UsesCovering,
                    UsesIndexOnlyExtrema: state.UsesExtrema,
                    UsesComplexUnnest: state.HasComplexUnnest,
                    MaterializesOutputRows: state.ChildMaterializesValues || (includeProjectOp && root.Kind == PhysicalOperatorKind.Project),
                    PhysicalIndexNumber: state.PhysIdxNum,
                    SourceTableName: bound.Sources[0].TableName,
                    UsesStreamDistinct: state.UsesStreamDistinct,
                    UsesStreamAggregate: state.UsesStreamAggregate,
                    UsesTopNHeap: state.UsesTopNHeap,
                    UsesSubqueryApply: state.UsesSubqueryApply);
                return true;
            }
        }

        return false;
    }

    private static PhysicalPlanNode? FindNodeKind(PhysicalPlanNode node, PhysicalOperatorKind kind)
    {
        if (node.Kind == kind)
        {
            return node;
        }
        if (!node.Children.IsDefaultOrEmpty)
        {
            for (int i = 0; i < node.Children.Length; i++)
            {
                if (FindNodeKind(node.Children[i], kind) is { } found)
                {
                    return found;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Instantiates a live Family 3 join <see cref="IPhysicalOperator"/> subtree directly from a DPccp-produced
    /// <see cref="PhysicalPlanNode"/> tree (<c>IndexedNestedLoopJoinOp</c>, <c>GraceHashJoinOperator</c>,
    /// <c>MergeJoinOp</c>, <c>NestedLoopJoinOp</c>, <c>DerivedScopeOp</c>, <c>TableScanOp</c>, <c>IndexSeekOp</c>,
    /// <c>MultiIndexSeekOp</c>, and <c>SlotFilterOp</c>; Wave R7).
    /// </summary>
    internal static bool TryBuildJoinSubtree(
        PhysicalPlanNode joinRoot,
        BoundSelect bound,
        ISqlDatabase database,
        RowReader?[] readers,
        List<NativeVariant[]>?[]? joinedDerived,
        bool[]? joinedDerivedOrdered,
        IFamily3ExecutionHost? host,
        out IPhysicalOperator? operatorRoot,
        out List<IPhysicalOperator>? liveJoinOps,
        out bool whereFullyConsumed,
        out bool usedDerivedScope)
    {
        operatorRoot = null;
        liveJoinOps = null;
        whereFullyConsumed = false;
        usedDerivedScope = false;

        if (!IsFamily1To3PlanTree(joinRoot))
        {
            return false;
        }

        var joinOps = new List<IPhysicalOperator>(4);
        bool localUsedDerived = false;
        int singleWhereSlot = Family3ExecutionHelpers.ClassifySingleSlotWhere(bound);
        bool pushedSingleWhereSlot = false;

        IPhysicalOperator? built = BuildJoinTreeNode(
            joinRoot,
            bound,
            database,
            readers,
            joinedDerived,
            joinedDerivedOrdered,
            host,
            singleWhereSlot,
            joinOps,
            ref localUsedDerived,
            ref pushedSingleWhereSlot,
            out int _);

        if (built is null)
        {
            return false;
        }

        operatorRoot = built;
        liveJoinOps = joinOps;
        // Keep final post-join WhereRow verification active unless WHERE was null (safe & exact for all residual predicates!).
        whereFullyConsumed = bound.Where is null;
        usedDerivedScope = localUsedDerived;
        return true;
    }

    private static bool IsCompiledSingleSlotLeafPredicate(PhysicalPlanNode node) =>
        node.HasSingleSlotLeafPredicate
        && node.PredicateProgram is { UsesSubqueries: false, UsesDomainFunctions: false, HasVolatileOrHostCall: false } prog
        && prog.BoundHostFunctions.Count == 0
        && prog.HostContext is null;

    private static IPhysicalOperator? BuildJoinTreeNode(
        PhysicalPlanNode node,
        BoundSelect bound,
        ISqlDatabase database,
        RowReader?[] readers,
        List<NativeVariant[]>?[]? joinedDerived,
        bool[]? joinedDerivedOrdered,
        IFamily3ExecutionHost? host,
        int singleWhereSlot,
        List<IPhysicalOperator> liveJoinOps,
        ref bool usedDerivedScope,
        ref bool pushedSingleWhereSlot,
        out int singleOutputSlot)
    {
        singleOutputSlot = -1;
        int totalSources = bound.Sources.Count;

        switch (node.Kind)
        {
            case PhysicalOperatorKind.TableScan:
                {
                    int slot = node.SourceSlot;
                    if ((uint)slot >= (uint)totalSources || bound.Sources[slot].Subquery is not null || readers[slot] is null)
                    {
                        return null;
                    }
                    singleOutputSlot = slot;
                    ExpressionProgram? leafPred = IsCompiledSingleSlotLeafPredicate(node)
                        ? node.PredicateProgram
                        : null;
                    if (host is null && node.PredicateProgram is not null && (leafPred is null || !node.PredicateCoversAllNodePredicates))
                    {
                        return null;
                    }
                    PhysicalPlanNode scanMeta = leafPred is null && node.PredicateProgram is not null
                        ? node with { PredicateProgram = null }
                        : node;
                    return new TableScanOp(scanMeta, bound.Sources[slot].Table, predicateProgram: leafPred, sharedReader: readers[slot], deferPredicateErrors: host is not null);
                }

            case PhysicalOperatorKind.IndexSeek:
                {
                    int slot = node.SourceSlot;
                    if ((uint)slot >= (uint)totalSources
                        || bound.Sources[slot].Subquery is not null
                        || readers[slot] is null
                        || node.PhysicalIndexNumber is not int idxNum
                        || idxNum < 0
                        || idxNum >= bound.Sources[slot].Table.PhysicalIndexes.Count)
                    {
                        return null;
                    }
                    TableDefinition tbl = bound.Sources[slot].Table;
                    PhysicalIndex pi = tbl.PhysicalIndexes[idxNum];
                    singleOutputSlot = slot;
                    ExpressionProgram? leafPred = IsCompiledSingleSlotLeafPredicate(node)
                        ? node.PredicateProgram
                        : null;
                    if (host is null && node.PredicateProgram is not null && (leafPred is null || !node.PredicateCoversAllNodePredicates))
                    {
                        return null;
                    }
                    PhysicalPlanNode seekMeta = leafPred is null && node.PredicateProgram is not null
                        ? node with { PredicateProgram = null }
                        : node;
                    return new IndexSeekOp(
                        seekMeta,
                        tbl,
                        pi,
                        reverse: node.ReverseIndexTraversal,
                        seekBounds: node.SeekBounds,
                        residualPredicateProgram: leafPred,
                        sortByRowId: node.DeliveredOrder.Kind == PhysicalOrderKind.StorageOrder,
                        sharedReader: readers[slot],
                        deferPredicateErrors: host is not null);
                }

            case PhysicalOperatorKind.MultiIndexSeek:
                {
                    int slot = node.SourceSlot;
                    if ((uint)slot >= (uint)totalSources
                        || bound.Sources[slot].Subquery is not null
                        || readers[slot] is null
                        || node.PhysicalIndexNumber is not int idxNum
                        || idxNum < 0
                        || idxNum >= bound.Sources[slot].Table.PhysicalIndexes.Count
                        || node.SeekBounds.IsDefaultOrEmpty)
                    {
                        return null;
                    }
                    TableDefinition tbl = bound.Sources[slot].Table;
                    PhysicalIndex pi = tbl.PhysicalIndexes[idxNum];
                    singleOutputSlot = slot;
                    ExpressionProgram? leafPred = IsCompiledSingleSlotLeafPredicate(node)
                        ? node.PredicateProgram
                        : null;
                    if (host is null && node.PredicateProgram is not null && (leafPred is null || !node.PredicateCoversAllNodePredicates))
                    {
                        return null;
                    }
                    PhysicalPlanNode multiMeta = leafPred is null && node.PredicateProgram is not null
                        ? node with { PredicateProgram = null }
                        : node;
                    return new MultiIndexSeekOp(
                        multiMeta,
                        tbl,
                        pi,
                        node.SeekBounds,
                        residualPredicateProgram: leafPred,
                        sharedReader: readers[slot],
                        deferPredicateErrors: host is not null);
                }

            case PhysicalOperatorKind.DerivedScope:
                {
                    int slot = node.SourceSlot;
                    if ((uint)slot >= (uint)totalSources || bound.Sources[slot].Subquery is not { } sub)
                    {
                        return null;
                    }
                    usedDerivedScope = true;
                    singleOutputSlot = slot;
                    var derivedOp = new DerivedScopeOp(
                        node,
                        sub,
                        sourceSlot: slot,
                        referencedColumns: bound.Sources[slot].ReferencedColumns,
                        elideInnerOrder: false,
                        derivedRowLimit: null,
                        skipDeletedRows: host?.SkipDeletedRows ?? false,
                        trackUnordered: true,
                        materializeAllAtOpen: true,
                        explicitParameters: host?.CopyNullableParameters());
                    return new DerivedScopeBindingOp(derivedOp, slot, joinedDerived, joinedDerivedOrdered, host?.JoinedDerivedBaseRowIds);
                }

            case PhysicalOperatorKind.Filter:
                {
                    bool hasCompiledLeafPred = IsCompiledSingleSlotLeafPredicate(node);
                    // Gate 4 B-2 / B-3: standalone execution (host == null) has no SelectCursor post-join WHERE
                    // verification and cannot materialize host-backed SlotFilterOp, so refuse unless the node carries
                    // a complete, self-contained single-slot leaf predicate.
                    if (host is null && (!hasCompiledLeafPred || !node.PredicateCoversAllNodePredicates))
                    {
                        return null;
                    }
                    IPhysicalOperator? child = BuildJoinTreeNode(
                        node.Children[0], bound, database, readers, joinedDerived, joinedDerivedOrdered, host,
                        singleWhereSlot, liveJoinOps, ref usedDerivedScope, ref pushedSingleWhereSlot, out singleOutputSlot);
                    if (child is null)
                    {
                        return null;
                    }
                    // Apply selective pushed single-slot WHERE early on EVERY filtered leaf scan (including multi-table
                    // star joins where WHERE spans > 1 table and singleWhereSlot == -1; Wave W225).
                    if (singleOutputSlot >= 0 && bound.Sources[singleOutputSlot].Subquery is null)
                    {
                        if (hasCompiledLeafPred && readers[singleOutputSlot] is { } slotReader)
                        {
                            return new SlotFilterOp(node, child, singleOutputSlot, slotReader, node.PredicateProgram!, deferPredicateErrors: host is not null);
                        }
                        if (host is not null
                            && singleOutputSlot == singleWhereSlot
                            && bound.Where is { UsesSubqueries: false, UsesDomainFunctions: false, HasVolatileOrHostCall: false })
                        {
                            pushedSingleWhereSlot = true;
                            return new SlotFilterOp(node, child, singleOutputSlot, host);
                        }
                    }
                    if (host is null)
                    {
                        child.Dispose();
                        return null;
                    }
                    return child;
                }

            case PhysicalOperatorKind.IndexedNestedLoopJoin:
                {
                    if (node.HasResidualJoinPredicates
                        || node.EquiJoinKeys.IsDefaultOrEmpty
                        || node.JoinKind is not { } jKind
                        || jKind == LogicalJoinKind.Right
                        || (jKind == LogicalJoinKind.Anti && node.NullAwareAnti))
                    {
                        return null;
                    }
                    PhysicalPlanNode leftNode = node.Children[0];
                    PhysicalPlanNode rightNode = node.Children[1];
                    // Gate 4 B-3 / M-4: standalone execution (host == null) cannot rely on SelectCursor post-join WHERE
                    // re-verification if the inner leaf carried a pushed Filter, SeekBounds, or partial/uncompiled predicate.
                    if (host is null
                        && (rightNode.Kind == PhysicalOperatorKind.Filter
                            || !rightNode.SeekBounds.IsDefaultOrEmpty
                            || (rightNode.PredicateProgram is not null
                                && (jKind != LogicalJoinKind.Inner
                                    || !IsCompiledSingleSlotLeafPredicate(rightNode)
                                    || !rightNode.PredicateCoversAllNodePredicates))))
                    {
                        return null;
                    }
                    int innerSlot = rightNode.SourceSlot;
                    if ((uint)innerSlot >= (uint)totalSources
                        || bound.Sources[innerSlot].Subquery is not null
                        || readers[innerSlot] is null)
                    {
                        return null;
                    }
                    if (!Family3ExecutionHelpers.TryResolvePhysicalEquiJoinKeys(bound, node.EquiJoinKeys, out List<PureEquiJoinKeyPair> keyPairs))
                    {
                        return null;
                    }
                    TableDefinition innerTable = bound.Sources[innerSlot].Table;
                    if (!Family3ExecutionHelpers.TryFindBestInljIndex(
                        bound,
                        innerTable,
                        keyPairs,
                        node.PhysicalIndexNumber,
                        out PhysicalIndex? bestIdx,
                        out List<PureEquiJoinKeyPair> prefixPairs,
                        out List<PureEquiJoinKeyPair> extraPairs,
                        out FieldKeyCodec[] prefixCodecs,
                        out ColumnDescriptor[] prefixInnerCols,
                        out bool[] prefixAsc,
                        out SqlKeyComparer? recheckComp))
                    {
                        return null;
                    }

                    IPhysicalOperator? outerOp = BuildJoinTreeNode(
                        leftNode, bound, database, readers, joinedDerived, joinedDerivedOrdered, host,
                        singleWhereSlot, liveJoinOps, ref usedDerivedScope, ref pushedSingleWhereSlot, out int outerSingleSlot);
                    if (outerOp is null)
                    {
                        return null;
                    }

                    ExpressionProgram? innerLeafPred = null;
                    if (jKind == LogicalJoinKind.Inner)
                    {
                        if (IsCompiledSingleSlotLeafPredicate(rightNode))
                        {
                            innerLeafPred = rightNode.PredicateProgram;
                        }
                        else if (rightNode.Kind == PhysicalOperatorKind.Filter
                            && !rightNode.Children.IsDefaultOrEmpty
                            && IsCompiledSingleSlotLeafPredicate(rightNode.Children[0]))
                        {
                            innerLeafPred = rightNode.Children[0].PredicateProgram;
                        }
                    }

                    var inljOp = new IndexedNestedLoopJoinOp(
                        node,
                        outerOp,
                        jKind,
                        innerTable,
                        bestIdx!,
                        innerSlot,
                        totalSources,
                        prefixPairs,
                        extraPairs,
                        prefixCodecs,
                        prefixInnerCols,
                        prefixAsc,
                        recheckComp!,
                        readers,
                        joinedDerived,
                        outerSingleSlot: outerSingleSlot,
                        innerPredicateProgram: innerLeafPred,
                        deferInnerPredicateErrors: host is not null);
                    liveJoinOps.Add(inljOp);
                    return inljOp;
                }

            case PhysicalOperatorKind.GraceHashJoin:
                {
                    if (node.HasResidualJoinPredicates
                        || node.EquiJoinKeys.IsDefaultOrEmpty
                        || node.JoinKind is not { } jKind)
                    {
                        return null;
                    }
                    if (!Family3ExecutionHelpers.TryResolvePhysicalEquiJoinKeys(bound, node.EquiJoinKeys, out List<PureEquiJoinKeyPair> keyPairs)
                        || !Family3ExecutionHelpers.TryBuildKeySpecsAndComparer(bound, keyPairs, null, out _, out SqlKeyComparer? comparer))
                    {
                        return null;
                    }
                    PhysicalPlanNode leftNode = node.Children[0];
                    PhysicalPlanNode rightNode = node.Children[1];
                    int[] leftSlots = ExtractSlotsArray(leftNode);
                    int[] rightSlots = ExtractSlotsArray(rightNode);
                    if (leftSlots.Length == 0 || rightSlots.Length == 0)
                    {
                        return null;
                    }

                    IPhysicalOperator? leftOp = BuildJoinTreeNode(
                        leftNode, bound, database, readers, joinedDerived, joinedDerivedOrdered, host,
                        singleWhereSlot, liveJoinOps, ref usedDerivedScope, ref pushedSingleWhereSlot, out int leftSingleSlot);
                    if (leftOp is null)
                    {
                        return null;
                    }
                    IPhysicalOperator? rightOp = BuildJoinTreeNode(
                        rightNode, bound, database, readers, joinedDerived, joinedDerivedOrdered, host,
                        singleWhereSlot, liveJoinOps, ref usedDerivedScope, ref pushedSingleWhereSlot, out int rightSingleSlot);
                    if (rightOp is null)
                    {
                        leftOp.Dispose();
                        return null;
                    }

                    var ghjOp = new GraceHashJoinOperator(
                        node,
                        leftOp,
                        rightOp,
                        jKind,
                        keyPairs,
                        comparer!,
                        totalSources,
                        leftSlots,
                        rightSlots,
                        readers,
                        joinedDerived,
                        leftSingleSlot: leftSingleSlot,
                        rightSingleSlot: rightSingleSlot,
                        preferredBuildRight: node.BuildRight,
                        nullAwareAnti: node.NullAwareAnti);
                    liveJoinOps.Add(ghjOp);
                    return ghjOp;
                }

            case PhysicalOperatorKind.MergeJoin:
                {
                    if (node.HasResidualJoinPredicates
                        || node.EquiJoinKeys.IsDefaultOrEmpty
                        || node.JoinKind is not { } jKind
                        || (jKind == LogicalJoinKind.Anti && node.NullAwareAnti))
                    {
                        return null;
                    }
                    if (!Family3ExecutionHelpers.TryResolvePhysicalEquiJoinKeys(bound, node.EquiJoinKeys, out List<PureEquiJoinKeyPair> keyPairs))
                    {
                        return null;
                    }
                    PhysicalPlanNode leftNode = node.Children[0];
                    PhysicalPlanNode rightNode = node.Children[1];
                    if (leftNode.DeliveredOrder.Kind is not (PhysicalOrderKind.IndexOrder or PhysicalOrderKind.ExplicitKeys)
                        || rightNode.DeliveredOrder.Kind is not (PhysicalOrderKind.IndexOrder or PhysicalOrderKind.ExplicitKeys)
                        || leftNode.DeliveredOrder.Keys.IsDefaultOrEmpty
                        || rightNode.DeliveredOrder.Keys.IsDefaultOrEmpty
                        || keyPairs.Count > leftNode.DeliveredOrder.Keys.Length
                        || keyPairs.Count > rightNode.DeliveredOrder.Keys.Length)
                    {
                        return null;
                    }
                    var keyDesc = new bool[keyPairs.Count];
                    for (int k = 0; k < keyPairs.Count; k++)
                    {
                        OrderKeyRequirement lk = leftNode.DeliveredOrder.Keys[k];
                        OrderKeyRequirement rk = rightNode.DeliveredOrder.Keys[k];
                        // Gate 4 B-2: enforce exact per-key prefix alignment against both children's DeliveredOrder!
                        if (lk.Descending != rk.Descending
                            || lk.MemoPrefix || rk.MemoPrefix
                            || lk.IsGuid != rk.IsGuid
                            || !OrderKeyMatchesEndpoint(lk, keyPairs[k].Outer)
                            || !OrderKeyMatchesEndpoint(rk, keyPairs[k].Inner))
                        {
                            return null;
                        }
                        keyDesc[k] = lk.Descending;
                    }
                    if (!Family3ExecutionHelpers.TryBuildKeySpecsAndComparer(bound, keyPairs, keyDesc, out _, out SqlKeyComparer? comparer))
                    {
                        return null;
                    }

                    IPhysicalOperator? leftOp = BuildJoinTreeNode(
                        leftNode, bound, database, readers, joinedDerived, joinedDerivedOrdered, host,
                        singleWhereSlot, liveJoinOps, ref usedDerivedScope, ref pushedSingleWhereSlot, out int leftSingleSlot);
                    if (leftOp is null)
                    {
                        return null;
                    }
                    IPhysicalOperator? rightOp = BuildJoinTreeNode(
                        rightNode, bound, database, readers, joinedDerived, joinedDerivedOrdered, host,
                        singleWhereSlot, liveJoinOps, ref usedDerivedScope, ref pushedSingleWhereSlot, out int rightSingleSlot);
                    if (rightOp is null)
                    {
                        leftOp.Dispose();
                        return null;
                    }

                    var mjOp = new MergeJoinOp(
                        node,
                        leftOp,
                        rightOp,
                        jKind,
                        keyPairs,
                        comparer!,
                        keyDesc,
                        totalSources,
                        readers,
                        joinedDerived,
                        leftSingleSlot: leftSingleSlot,
                        rightSingleSlot: rightSingleSlot);
                    liveJoinOps.Add(mjOp);
                    return mjOp;
                }

            case PhysicalOperatorKind.NestedLoopJoin:
                {
                    if (node.HasResidualJoinPredicates
                        || node.JoinKind is not { } jKind
                        || (jKind != LogicalJoinKind.Cross && node.EquiJoinKeys.IsDefaultOrEmpty))
                    {
                        return null;
                    }
                    if (jKind != LogicalJoinKind.Cross
                        && (ContainsDerivedScope(node.Children[0]) || ContainsDerivedScope(node.Children[1])))
                    {
                        // Derived-table cardinalities are estimated at plan time and can be much larger at runtime;
                        // upgrade pure equi-joins over derived children to live spillable GraceHashJoinOperator!
                        goto case PhysicalOperatorKind.GraceHashJoin;
                    }
                    JoinTuplePredicate? eqPred = null;
                    JoinTuplePredicate3Vl? eqPred3Vl = null;
                    if (jKind != LogicalJoinKind.Cross)
                    {
                        if (!Family3ExecutionHelpers.TryResolvePhysicalEquiJoinKeys(bound, node.EquiJoinKeys, out List<PureEquiJoinKeyPair> keyPairs)
                            || !Family3ExecutionHelpers.TryBuildKeySpecsAndComparer(bound, keyPairs, null, out SqlKeyColumnSpec[] keySpecs, out SqlKeyComparer? comp))
                        {
                            return null;
                        }
                        var lBuf = new NativeVariant[keyPairs.Count];
                        var lOwn = new bool[keyPairs.Count];
                        var rBuf = new NativeVariant[keyPairs.Count];
                        var rOwn = new bool[keyPairs.Count];
                        var seen = new uint[keyPairs.Count];
                        if (jKind == LogicalJoinKind.Anti && node.NullAwareAnti)
                        {
                            // Gate 4 M-1 (T-SQL-28): 3VL NullAwareAnti returns Unknown when any equi-key is NULL and
                            // no other equi-key proved unequal, False when any equi-key proved unequal, True when all equal.
                            eqPred3Vl = (RowId?[] tup, out SqlFailure? predFail) =>
                            {
                                predFail = null;
                                bool sawNull = false;
                                try
                                {
                                    for (int k = 0; k < keyPairs.Count; k++)
                                    {
                                        if (!Family3ExecutionHelpers.TryReadJoinEndpointVariant(readers, joinedDerived, tup, keyPairs[k].Outer, keyPairs[k].Inner.KnownNativeType, ref seen[k], out lBuf[k], out lOwn[k])
                                            || !Family3ExecutionHelpers.TryReadJoinEndpointVariant(readers, joinedDerived, tup, keyPairs[k].Inner, keyPairs[k].Outer.KnownNativeType, ref seen[k], out rBuf[k], out rOwn[k]))
                                        {
                                            predFail = SqlFailure.Open(SqlPhase.Open, "GraceHash.FallbackRequired", "runtime key incompatible in NLJ");
                                            return JoinPredicate3VlResult.Failed;
                                        }
                                        if (lBuf[k].Vt is (ushort)VarType.Null or (ushort)VarType.Empty
                                            || rBuf[k].Vt is (ushort)VarType.Null or (ushort)VarType.Empty)
                                        {
                                            sawNull = true;
                                            continue;
                                        }
                                        bool ok = keySpecs[k].IsGuid
                                            ? RelationalOrder.TryCompareGuid(lBuf[k], rBuf[k], out int c)
                                            : RelationalOrder.TryCompare(lBuf[k], rBuf[k], comp!.Collation, out c);
                                        if (!ok)
                                        {
                                            predFail = SqlFailure.Open(
                                                SqlPhase.Open,
                                                "NotModelled.MixedOrderTypes",
                                                "comparison over values the relational order does not rank against each other");
                                            return JoinPredicate3VlResult.Failed;
                                        }
                                        if (c != 0)
                                        {
                                            return JoinPredicate3VlResult.False;
                                        }
                                    }
                                    return sawNull ? JoinPredicate3VlResult.Unknown : JoinPredicate3VlResult.True;
                                }
                                finally
                                {
                                    Family3ExecutionHelpers.ClearOwnedKeyBuf(lBuf, lOwn, keyPairs.Count);
                                    Family3ExecutionHelpers.ClearOwnedKeyBuf(rBuf, rOwn, keyPairs.Count);
                                }
                            };
                        }
                        else
                        {
                            eqPred = (RowId?[] tup, out SqlFailure? predFail) =>
                            {
                                predFail = null;
                                try
                                {
                                    for (int k = 0; k < keyPairs.Count; k++)
                                    {
                                        if (!Family3ExecutionHelpers.TryReadJoinEndpointVariant(readers, joinedDerived, tup, keyPairs[k].Outer, keyPairs[k].Inner.KnownNativeType, ref seen[k], out lBuf[k], out lOwn[k])
                                            || !Family3ExecutionHelpers.TryReadJoinEndpointVariant(readers, joinedDerived, tup, keyPairs[k].Inner, keyPairs[k].Outer.KnownNativeType, ref seen[k], out rBuf[k], out rOwn[k]))
                                        {
                                            predFail = SqlFailure.Open(SqlPhase.Open, "GraceHash.FallbackRequired", "runtime key incompatible in NLJ");
                                            return RowTest.Failed;
                                        }
                                        if (lBuf[k].Vt is (ushort)VarType.Null or (ushort)VarType.Empty
                                            || rBuf[k].Vt is (ushort)VarType.Null or (ushort)VarType.Empty)
                                        {
                                            return RowTest.NoMatch;
                                        }
                                    }
                                    if (!comp!.TryAreSqlKeysEqual(lBuf, rBuf, out bool eq, out predFail))
                                    {
                                        return RowTest.Failed;
                                    }
                                    return eq ? RowTest.Match : RowTest.NoMatch;
                                }
                                finally
                                {
                                    Family3ExecutionHelpers.ClearOwnedKeyBuf(lBuf, lOwn, keyPairs.Count);
                                    Family3ExecutionHelpers.ClearOwnedKeyBuf(rBuf, rOwn, keyPairs.Count);
                                }
                            };
                        }
                    }

                    IPhysicalOperator? leftOp = BuildJoinTreeNode(
                        node.Children[0], bound, database, readers, joinedDerived, joinedDerivedOrdered, host,
                        singleWhereSlot, liveJoinOps, ref usedDerivedScope, ref pushedSingleWhereSlot, out int leftSingleSlot);
                    if (leftOp is null)
                    {
                        return null;
                    }
                    IPhysicalOperator? rightOp = BuildJoinTreeNode(
                        node.Children[1], bound, database, readers, joinedDerived, joinedDerivedOrdered, host,
                        singleWhereSlot, liveJoinOps, ref usedDerivedScope, ref pushedSingleWhereSlot, out int rightSingleSlot);
                    if (rightOp is null)
                    {
                        leftOp.Dispose();
                        return null;
                    }

                    var nljOp = new NestedLoopJoinOp(
                        node,
                        leftOp,
                        rightOp,
                        jKind,
                        totalSources,
                        leftSingleSlot: leftSingleSlot,
                        rightSingleSlot: rightSingleSlot,
                        predicate: eqPred,
                        predicate3Vl: eqPred3Vl,
                        nullAwareAnti: node.NullAwareAnti);
                    liveJoinOps.Add(nljOp);
                    return nljOp;
                }

            default:
                return null;
        }
    }

    private static bool OrderKeyMatchesEndpoint(OrderKeyRequirement ok, PureEquiJoinKeyEndpoint ep)
    {
        if (!ep.IsDerived)
        {
            return ok.SourceSlot == ep.Slot && ok.ColumnPhysicalNumber == ep.BaseColumn!.PhysicalNumber;
        }
        return ep.DerivedColumnIndex >= 0
            && ok.SourceSlot == ep.Slot
            && ok.ColumnPhysicalNumber < 0
            && ok.OutputColumnIndex == ep.DerivedColumnIndex;
    }

    private static bool ContainsDerivedScope(PhysicalPlanNode node)
    {
        if (node.Kind == PhysicalOperatorKind.DerivedScope) return true;
        if (node.Children.IsDefaultOrEmpty) return false;
        for (int i = 0; i < node.Children.Length; i++)
        {
            if (ContainsDerivedScope(node.Children[i])) return true;
        }
        return false;
    }

    private static int[] ExtractSlotsArray(PhysicalPlanNode node)
    {
        if (!node.OutputSlots.IsDefaultOrEmpty)
        {
            return [.. node.OutputSlots];
        }
        return node.SourceSlot >= 0 ? [node.SourceSlot] : [];
    }

    private sealed class OwnedJoinResourcesOp(
        IPhysicalOperator inner,
        RowReader?[] readers,
        List<NativeVariant[]>?[]? joinedDerived) : IPhysicalOperator
    {
        private bool _disposed;
        public PhysicalPlanNode Metadata => inner.Metadata;
        public bool Open(PhysicalExecutionContext context, out SqlFailure? failure) => inner.Open(context, out failure);
        public PullStatus PullNext(PhysicalExecutionContext context, out PhysicalRow row, out SqlFailure? failure) => inner.PullNext(context, out row, out failure);
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            inner.Dispose();
            for (int i = 0; i < readers.Length; i++) readers[i]?.Dispose();
            if (joinedDerived is not null)
            {
                for (int i = 0; i < joinedDerived.Length; i++)
                {
                    if (joinedDerived[i] is { } rows)
                    {
                        DerivedScopeOp.ClearOwnedRows(rows);
                        joinedDerived[i] = null;
                    }
                }
            }
        }
    }

    private struct BuildState
    {
        public IReadOnlyDictionary<int, int>? CoveringPhysicalToSlot;
        public bool HasComplexUnnest;
        public PhysicalOperatorKind LeafKind;
        public bool UsesIndexSeek;
        public bool UsesCovering;
        public bool UsesExtrema;
        public int? PhysIdxNum;
        public bool ChildPredicateAlreadyFused;
        public bool ChildIsAggregate;
        public bool ChildMaterializesValues;
        public int MaterializedWidth;
        public bool UsesStreamDistinct;
        public bool UsesStreamAggregate;
        public bool UsesTopNHeap;
        public bool UsesSubqueryApply;
    }

    private static bool TryBuildCore(
        PhysicalPlanNode root,
        BoundSelect bound,
        ISqlDatabase database,
        bool allowFamily2,
        out IPhysicalOperator? operatorRoot,
        out Family1PipelineInfo info,
        RowReader? sharedReader,
        int?[]? effectiveFieldTypes,
        bool includeProjectOp)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(bound);
        ArgumentNullException.ThrowIfNull(database);

        operatorRoot = null;
        info = default;

        bool validTree = allowFamily2 ? IsFamily1Or2PlanTree(root) : IsFamily1PlanTree(root);
        if (!validTree
            || bound.Sources.Count != 1
            || bound.Sources[0].Subquery is not null
            || bound.Sources[0].Table is not { } table)
        {
            return false;
        }

        string tableName = bound.Sources[0].TableName;
        var state = new BuildState { LeafKind = PhysicalOperatorKind.TableScan };

        IPhysicalOperator? built = BuildNode(
            root,
            bound,
            table,
            sharedReader,
            effectiveFieldTypes,
            includeProjectOp,
            allowFamily2,
            ref state);

        if (built is null)
        {
            return false;
        }

        bool materializesOutput = state.UsesCovering
            || state.UsesExtrema
            || state.ChildMaterializesValues
            || (includeProjectOp && root.Kind == PhysicalOperatorKind.Project);
        operatorRoot = built;
        info = new Family1PipelineInfo(
            LeafKind: state.LeafKind,
            UsesIndexSeek: state.UsesIndexSeek,
            UsesCoveringIndexScan: state.UsesCovering,
            UsesIndexOnlyExtrema: state.UsesExtrema,
            UsesComplexUnnest: state.HasComplexUnnest,
            MaterializesOutputRows: materializesOutput,
            PhysicalIndexNumber: state.PhysIdxNum,
            SourceTableName: tableName,
            UsesStreamDistinct: state.UsesStreamDistinct,
            UsesStreamAggregate: state.UsesStreamAggregate,
            UsesTopNHeap: state.UsesTopNHeap);
        return true;
    }

    private static IPhysicalOperator? BuildNode(
        PhysicalPlanNode node,
        BoundSelect bound,
        TableDefinition table,
        RowReader? sharedReader,
        int?[]? effectiveFieldTypes,
        bool includeProjectOp,
        bool allowFamily2,
        ref BuildState state)
    {
        switch (node.Kind)
        {
            case PhysicalOperatorKind.TableScan:
                {
                    state.LeafKind = PhysicalOperatorKind.TableScan;
                    IReadOnlyList<ComplexValueExpansion> complex = !node.ComplexExpansions.IsDefaultOrEmpty
                        ? node.ComplexExpansions
                        : bound.ComplexExpansionList;
                    bool attachComplex = complex.Count > 0;
                    // When ComplexUnnest is active, predicate runs AFTER unnesting (complex slots must be populated first!).
                    ExpressionProgram? fusedPred = attachComplex ? null : node.PredicateProgram;
                    if (fusedPred is not null)
                    {
                        state.ChildPredicateAlreadyFused = true;
                    }
                    IPhysicalOperator scan = new TableScanOp(node, table, predicateProgram: fusedPred, sharedReader: sharedReader);
                    if (attachComplex)
                    {
                        state.HasComplexUnnest = true;
                        var unnestMeta = node with { Kind = PhysicalOperatorKind.ComplexUnnest, SegmentId = $"complex-unnest:{node.OperatorId}" };
                        scan = new ComplexUnnestOp(unnestMeta, scan, table, complex, sharedParentReader: sharedReader);
                        if (node.PredicateProgram is { } postPred)
                        {
                            state.ChildPredicateAlreadyFused = true;
                            scan = new FilterOp(node, scan, postPred, table, sharedReader: sharedReader, childCarriesComplexSlots: true);
                        }
                    }
                    return scan;
                }

            case PhysicalOperatorKind.IndexSeek:
                {
                    if (node.PhysicalIndexNumber is not int idxNum
                        || idxNum < 0
                        || idxNum >= table.PhysicalIndexes.Count)
                    {
                        return null;
                    }
                    PhysicalIndex pi = table.PhysicalIndexes[idxNum];
                    state.LeafKind = PhysicalOperatorKind.IndexSeek;
                    state.PhysIdxNum = idxNum;
                    state.UsesIndexSeek = !node.SeekBounds.IsDefaultOrEmpty;
                    bool sortByRowId = node.DeliveredOrder.Kind == PhysicalOrderKind.StorageOrder;
                    ExpressionProgram? fusedPred = node.PredicateProgram;
                    if (fusedPred is not null)
                    {
                        state.ChildPredicateAlreadyFused = true;
                    }
                    return new IndexSeekOp(
                        node,
                        table,
                        pi,
                        reverse: node.ReverseIndexTraversal,
                        seekBounds: node.SeekBounds,
                        residualPredicateProgram: fusedPred,
                        sortByRowId: sortByRowId,
                        sharedReader: sharedReader);
                }

            case PhysicalOperatorKind.MultiIndexSeek:
                {
                    if (node.PhysicalIndexNumber is not int idxNum
                        || idxNum < 0
                        || idxNum >= table.PhysicalIndexes.Count
                        || node.SeekBounds.IsDefaultOrEmpty)
                    {
                        return null;
                    }
                    PhysicalIndex pi = table.PhysicalIndexes[idxNum];
                    state.LeafKind = PhysicalOperatorKind.MultiIndexSeek;
                    state.PhysIdxNum = idxNum;
                    state.UsesIndexSeek = true;
                    ExpressionProgram? fusedPred = node.PredicateProgram;
                    if (fusedPred is not null)
                    {
                        state.ChildPredicateAlreadyFused = true;
                    }
                    return new MultiIndexSeekOp(
                        node,
                        table,
                        pi,
                        node.SeekBounds,
                        residualPredicateProgram: fusedPred,
                        sharedReader: sharedReader);
                }

            case PhysicalOperatorKind.CoveringIndexScan:
                {
                    if (node.Contract.Provenance.RequiresBaseRowIds
                        || node.PhysicalIndexNumber is not int idxNum
                        || idxNum < 0
                        || idxNum >= table.PhysicalIndexes.Count)
                    {
                        return null;
                    }
                    PhysicalIndex pi = table.PhysicalIndexes[idxNum];
                    IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
                    if (pi.IgnoreNulls(idxRules) || !CatalogStatisticsProvider.IsLosslessCoveringIndex(table, pi))
                    {
                        return null;
                    }
                    // Decode all columns of the lossless covering index and map physical column number -> slot index.
                    var positions = new int[pi.Columns.Count];
                    var map = new Dictionary<int, int>(pi.Columns.Count);
                    for (int i = 0; i < pi.Columns.Count; i++)
                    {
                        positions[i] = i;
                        map[pi.Columns[i].PhysicalNumber] = i;
                    }
                    state.CoveringPhysicalToSlot = map;
                    state.LeafKind = PhysicalOperatorKind.CoveringIndexScan;
                    state.PhysIdxNum = idxNum;
                    state.UsesCovering = true;
                    state.UsesIndexSeek = !node.SeekBounds.IsDefaultOrEmpty;
                    state.ChildMaterializesValues = true;
                    state.MaterializedWidth = pi.Columns.Count;
                    return new CoveringIndexScanOp(
                        node,
                        table,
                        pi,
                        positions,
                        reverse: node.ReverseIndexTraversal,
                        seekBounds: node.SeekBounds);
                }

            case PhysicalOperatorKind.IndexOnlyExtrema:
                {
                    if (node.PhysicalIndexNumber is not int idxNum
                        || idxNum < 0
                        || idxNum >= table.PhysicalIndexes.Count
                        || node.ExtremaKind is not { } exKind)
                    {
                        return null;
                    }
                    PhysicalIndex pi = table.PhysicalIndexes[idxNum];
                    int targetPos = 0;
                    if (exKind is IndexExtremaKind.Min or IndexExtremaKind.Max && node.ExtremaColumnPhysicalNumber is int targetPhys)
                    {
                        targetPos = -1;
                        for (int i = 0; i < pi.Columns.Count; i++)
                        {
                            if (pi.Columns[i].PhysicalNumber == targetPhys)
                            {
                                targetPos = i;
                                break;
                            }
                        }
                        if (targetPos < 0)
                        {
                            return null;
                        }
                    }
                    state.LeafKind = PhysicalOperatorKind.IndexOnlyExtrema;
                    state.PhysIdxNum = idxNum;
                    state.UsesExtrema = true;
                    state.ChildMaterializesValues = true;
                    state.MaterializedWidth = 1;
                    return new IndexOnlyExtremaOp(
                        node,
                        table,
                        pi,
                        exKind,
                        targetPos,
                        prefixBounds: node.SeekBounds);
                }

            case PhysicalOperatorKind.ComplexUnnest:
                {
                    IPhysicalOperator? child = BuildNode(
                        node.Children[0], bound, table, sharedReader, effectiveFieldTypes, includeProjectOp, allowFamily2, ref state);
                    if (child is null)
                    {
                        return null;
                    }
                    IReadOnlyList<ComplexValueExpansion> complex = !node.ComplexExpansions.IsDefaultOrEmpty
                        ? node.ComplexExpansions
                        : bound.ComplexExpansionList;
                    if (complex.Count == 0)
                    {
                        return child;
                    }
                    state.HasComplexUnnest = true;
                    return new ComplexUnnestOp(node, child, table, complex, sharedParentReader: sharedReader);
                }

            case PhysicalOperatorKind.Filter:
                {
                    IPhysicalOperator? child = BuildNode(
                        node.Children[0], bound, table, sharedReader, effectiveFieldTypes, includeProjectOp, allowFamily2, ref state);
                    if (child is null)
                    {
                        return null;
                    }
                    // HashAggregateOp and StreamAggregateOp already evaluate bound.Having directly on group slots.
                    if (state.ChildIsAggregate
                        && bound.Having is not null
                        && (ReferenceEquals(node.PredicateProgram, bound.Having)
                            || node.Detail.StartsWith("Filter(HAVING", StringComparison.OrdinalIgnoreCase)))
                    {
                        return child;
                    }
                    ExpressionProgram? predProg = node.PredicateProgram ?? bound.Where;
                    bool isHavingPreFilter = bound.HavingPreFilter is not null && ReferenceEquals(predProg, bound.HavingPreFilter);
                    if (predProg is null || (state.ChildPredicateAlreadyFused && !isHavingPreFilter))
                    {
                        return child;
                    }
                    // CoveringIndexScan cannot run a base-field FilterOp without touching data pages — bail to caller.
                    if (state.UsesCovering && predProg.Fields.Count > 0)
                    {
                        child.Dispose();
                        return null;
                    }
                    return new FilterOp(
                        node,
                        child,
                        predProg,
                        table,
                        sharedReader: sharedReader,
                        childCarriesComplexSlots: state.HasComplexUnnest);
                }

            case PhysicalOperatorKind.Project:
                {
                    IPhysicalOperator? child = BuildNode(
                        node.Children[0], bound, table, sharedReader, effectiveFieldTypes, includeProjectOp, allowFamily2, ref state);
                    if (child is null)
                    {
                        return null;
                    }
                    if (!includeProjectOp && !state.UsesCovering && !state.ChildIsAggregate)
                    {
                        return child;
                    }
                    return BuildProjectOverChild(node, child, bound, table, sharedReader, effectiveFieldTypes, ref state);
                }

            case PhysicalOperatorKind.Aggregate when allowFamily2:
                {
                    IPhysicalOperator? child = BuildNode(
                        node.Children[0], bound, table, sharedReader, effectiveFieldTypes, includeProjectOp, allowFamily2, ref state);
                    if (child is null)
                    {
                        return null;
                    }
                    bool useStream = CanUseStreamAggregate(node, node.Children[0], bound);
                    bool useCoveringCursor = state.UsesCovering
                        && state.CoveringPhysicalToSlot is not null
                        && AreAggregateFieldsCovered(bound, state.CoveringPhysicalToSlot);
                    IReadOnlyDictionary<int, int>? aggCoveringMap = useCoveringCursor ? state.CoveringPhysicalToSlot : null;
                    RowReader? aggReader = useCoveringCursor ? null : sharedReader;
                    IPhysicalOperator aggOp = useStream
                        ? new StreamAggregateOp(
                            node,
                            child,
                            bound,
                            table: table,
                            sharedReader: aggReader,
                            childCarriesComplexSlots: state.HasComplexUnnest,
                            childMaterializesValues: state.ChildMaterializesValues,
                            coveringPhysicalToSlot: aggCoveringMap)
                        : new HashAggregateOp(
                            node,
                            child,
                            bound,
                            table: table,
                            sharedReader: aggReader,
                            childCarriesComplexSlots: state.HasComplexUnnest,
                            childMaterializesValues: state.ChildMaterializesValues,
                            coveringPhysicalToSlot: aggCoveringMap);
                    state.UsesStreamAggregate = useStream;
                    state.ChildIsAggregate = true;
                    state.CoveringPhysicalToSlot = null;
                    state.ChildMaterializesValues = true;
                    state.MaterializedWidth = bound.Keys.Count + bound.Aggregates.Count;
                    return aggOp;
                }

            case PhysicalOperatorKind.Distinct when allowFamily2:
                {
                    // R-SQL-3 SQL-DR: single-table SELECT DISTINCTROW never deduplicates by projected values;
                    // multi-table DISTINCTROW requires row-tuple provenance and cannot run on single-table Distinct ops.
                    if (bound.Predicate == SelectPredicate.DistinctRow)
                    {
                        if (bound.Sources.Count != 1 || bound.Tree is not null || bound.Sources[0].Subquery is not null)
                        {
                            return null;
                        }
                        return BuildNode(
                            node.Children[0], bound, table, sharedReader, effectiveFieldTypes, includeProjectOp, allowFamily2, ref state);
                    }

                    IPhysicalOperator? child = BuildNode(
                        node.Children[0], bound, table, sharedReader, effectiveFieldTypes, includeProjectOp, allowFamily2, ref state);
                    if (child is null)
                    {
                        return null;
                    }
                    bool useStream = CanUseStreamDistinct(node, node.Children[0], bound);
                    TableDefinition? distTable = state.UsesCovering || state.ChildIsAggregate ? null : table;
                    RowReader? distReader = state.UsesCovering || state.ChildIsAggregate ? null : sharedReader;
                    IPhysicalOperator distOp = useStream
                        ? new StreamDistinctOp(
                            node,
                            child,
                            bound,
                            table: distTable,
                            sharedReader: distReader,
                            effectiveFieldTypes: effectiveFieldTypes,
                            childCarriesComplexSlots: state.HasComplexUnnest,
                            childMaterializesValues: state.ChildMaterializesValues)
                        : new HashDistinctOp(
                            node,
                            child,
                            bound,
                            table: distTable,
                            sharedReader: distReader,
                            effectiveFieldTypes: effectiveFieldTypes,
                            childCarriesComplexSlots: state.HasComplexUnnest,
                            childMaterializesValues: state.ChildMaterializesValues,
                            materializedWidth: state.MaterializedWidth);
                    state.UsesStreamDistinct = useStream;
                    return distOp;
                }

            case PhysicalOperatorKind.Sort when allowFamily2:
                {
                    // For grouped queries where ORDER BY sits above Project(Aggregate(...)), BoundSelect.Order[j].Program
                    // references group slot indices [0..K+A-1]. For covering scans where ORDER BY references a non-projected
                    // covered column, Project would discard it. Place SortOp below ProjectOp and wrap ProjectOp on top!
                    if (node.Children[0].Kind == PhysicalOperatorKind.Project
                        && !node.Children[0].Children.IsDefaultOrEmpty
                        && bound.Predicate != SelectPredicate.Distinct
                        && (bound.Grouped || IsCoveringSubtree(node.Children[0].Children[0])))
                    {
                        PhysicalPlanNode projNode = node.Children[0];
                        IPhysicalOperator? preProjChild = BuildNode(
                            projNode.Children[0], bound, table, sharedReader, effectiveFieldTypes, includeProjectOp, allowFamily2, ref state);
                        if (preProjChild is null)
                        {
                            return null;
                        }
                        ResolveOrderBindings(bound, table, sharedReader, in state, out TableDefinition? liftTable, out RowReader? liftReader, out IReadOnlyDictionary<int, int>? liftCovering);
                        IPhysicalOperator sortOp = new SortOp(
                            node,
                            preProjChild,
                            bound,
                            table: liftTable,
                            sharedReader: liftReader,
                            childCarriesComplexSlots: !state.ChildIsAggregate && state.HasComplexUnnest,
                            childMaterializesValues: state.ChildMaterializesValues,
                            materializedWidth: state.MaterializedWidth,
                            coveringPhysicalToSlot: liftCovering);
                        return includeProjectOp || state.UsesCovering || state.ChildIsAggregate
                            ? BuildProjectOverChild(projNode, sortOp, bound, table, sharedReader, effectiveFieldTypes, ref state)
                            : sortOp;
                    }

                    IPhysicalOperator? child = BuildNode(
                        node.Children[0], bound, table, sharedReader, effectiveFieldTypes, includeProjectOp, allowFamily2, ref state);
                    if (child is null)
                    {
                        return null;
                    }
                    ResolveOrderBindings(bound, table, sharedReader, in state, out TableDefinition? sortTable, out RowReader? sortReader, out IReadOnlyDictionary<int, int>? sortCovering);
                    return new SortOp(
                        node,
                        child,
                        bound,
                        table: sortTable,
                        sharedReader: sortReader,
                        childCarriesComplexSlots: !state.ChildIsAggregate && state.HasComplexUnnest,
                        childMaterializesValues: state.ChildMaterializesValues,
                        materializedWidth: state.MaterializedWidth,
                        coveringPhysicalToSlot: sortCovering);
                }

            case PhysicalOperatorKind.TopNHeap when allowFamily2:
                {
                    state.UsesTopNHeap = true;
                    PhysicalPlanNode childNode = node.Children[0];

                    // TopNHeap -> Sort -> X (including TopNHeap -> Sort -> Project -> Aggregate / CoveringIndexScan):
                    // Lift ProjectOp above BOTH SortOp and TopNHeapOperator, and either fuse TopNHeap(Sort(X)) directly
                    // over X (O(N log k)) or pass SortEliminated = true over SortOp so TopN cuts in O(1) streaming mode (Gate 4 B-3).
                    if (childNode.Kind == PhysicalOperatorKind.Sort && !childNode.Children.IsDefaultOrEmpty)
                    {
                        PhysicalPlanNode? liftedProj = null;
                        PhysicalPlanNode sortInputNode = childNode.Children[0];
                        if (sortInputNode.Kind == PhysicalOperatorKind.Project
                            && !sortInputNode.Children.IsDefaultOrEmpty
                            && bound.Predicate != SelectPredicate.Distinct
                            && (bound.Grouped || IsCoveringSubtree(sortInputNode.Children[0])))
                        {
                            liftedProj = sortInputNode;
                            sortInputNode = sortInputNode.Children[0];
                        }

                        IPhysicalOperator? sortInputOp = BuildNode(
                            sortInputNode, bound, table, sharedReader, effectiveFieldTypes, includeProjectOp, allowFamily2, ref state);
                        if (sortInputOp is null)
                        {
                            return null;
                        }
                        ResolveOrderBindings(bound, table, sharedReader, in state, out TableDefinition? ordTable, out RowReader? ordReader, out IReadOnlyDictionary<int, int>? ordCovering);

                        bool isPercent = bound.Top?.Percent ?? node.TopPercent;
                        bool canFuseTopSort = !isPercent
                            && childNode.Contract.TieOrder != TieOrderPolicy.ExactAceQuicksortIfResident
                            && node.Contract.TieOrder != TieOrderPolicy.ExactAceQuicksortIfResident
                            && !SortOp.MayNeedCompositeLength510Key(Family2ExecutionHelpers.BuildOrderKeySpecs(bound));

                        IPhysicalOperator topOp;
                        if (canFuseTopSort)
                        {
                            topOp = new TopNHeapOperator(
                                node,
                                sortInputOp,
                                bound,
                                table: ordTable,
                                sharedReader: ordReader,
                                childCarriesComplexSlots: !state.ChildIsAggregate && state.HasComplexUnnest,
                                childMaterializesValues: state.ChildMaterializesValues,
                                materializedWidth: state.MaterializedWidth,
                                coveringPhysicalToSlot: ordCovering);
                        }
                        else
                        {
                            IPhysicalOperator sortOp = new SortOp(
                                childNode,
                                sortInputOp,
                                bound,
                                table: ordTable,
                                sharedReader: ordReader,
                                childCarriesComplexSlots: !state.ChildIsAggregate && state.HasComplexUnnest,
                                childMaterializesValues: state.ChildMaterializesValues,
                                materializedWidth: state.MaterializedWidth,
                                coveringPhysicalToSlot: ordCovering);
                            PhysicalPlanNode topMeta = isPercent ? node : (node with { SortEliminated = true });
                            topOp = new TopNHeapOperator(
                                topMeta,
                                sortOp,
                                bound,
                                table: ordTable,
                                sharedReader: ordReader,
                                childCarriesComplexSlots: !state.ChildIsAggregate && state.HasComplexUnnest,
                                childMaterializesValues: state.ChildMaterializesValues,
                                materializedWidth: state.MaterializedWidth,
                                coveringPhysicalToSlot: ordCovering);
                        }

                        return liftedProj is not null && (includeProjectOp || state.UsesCovering || state.ChildIsAggregate)
                            ? BuildProjectOverChild(liftedProj, topOp, bound, table, sharedReader, effectiveFieldTypes, ref state)
                            : topOp;
                    }

                    if (childNode.Kind == PhysicalOperatorKind.Project
                        && !childNode.Children.IsDefaultOrEmpty
                        && bound.Predicate != SelectPredicate.Distinct
                        && (bound.Grouped || IsCoveringSubtree(childNode.Children[0])))
                    {
                        IPhysicalOperator? preProjChild = BuildNode(
                            childNode.Children[0], bound, table, sharedReader, effectiveFieldTypes, includeProjectOp, allowFamily2, ref state);
                        if (preProjChild is null)
                        {
                            return null;
                        }
                        ResolveOrderBindings(bound, table, sharedReader, in state, out TableDefinition? liftTable, out RowReader? liftReader, out IReadOnlyDictionary<int, int>? liftCovering);
                        IPhysicalOperator topOp = new TopNHeapOperator(
                            node,
                            preProjChild,
                            bound,
                            table: liftTable,
                            sharedReader: liftReader,
                            childCarriesComplexSlots: !state.ChildIsAggregate && state.HasComplexUnnest,
                            childMaterializesValues: state.ChildMaterializesValues,
                            materializedWidth: state.MaterializedWidth,
                            coveringPhysicalToSlot: liftCovering);
                        return includeProjectOp || state.UsesCovering || state.ChildIsAggregate
                            ? BuildProjectOverChild(childNode, topOp, bound, table, sharedReader, effectiveFieldTypes, ref state)
                            : topOp;
                    }

                    IPhysicalOperator? child = BuildNode(
                        childNode, bound, table, sharedReader, effectiveFieldTypes, includeProjectOp, allowFamily2, ref state);
                    if (child is null)
                    {
                        return null;
                    }
                    ResolveOrderBindings(bound, table, sharedReader, in state, out TableDefinition? topTable, out RowReader? topReader, out IReadOnlyDictionary<int, int>? topCovering);
                    return new TopNHeapOperator(
                        node,
                        child,
                        bound,
                        table: topTable,
                        sharedReader: topReader,
                        childCarriesComplexSlots: !state.ChildIsAggregate && state.HasComplexUnnest,
                        childMaterializesValues: state.ChildMaterializesValues,
                        materializedWidth: state.MaterializedWidth,
                        coveringPhysicalToSlot: topCovering);
                }

            case PhysicalOperatorKind.SubqueryApply:
                {
                    if (node.Children.IsDefaultOrEmpty
                        || node.Children.Length < 1
                        || node.SubqueryIndex < 0
                        || node.SubqueryIndex >= bound.Subqueries.Count)
                    {
                        return null;
                    }
                    IPhysicalOperator? child = BuildNode(
                        node.Children[0], bound, table, sharedReader, effectiveFieldTypes, includeProjectOp, allowFamily2, ref state);
                    if (child is null)
                    {
                        return null;
                    }
                    state.UsesSubqueryApply = true;
                    BoundSubquery sub = bound.Subqueries[node.SubqueryIndex];
                    bool filterByExists = sub.Kind == SubqueryKind.Exists
                        && node.SubqueryIsTopLevelWhereConjunct
                        && !node.SubqueryIsNegated;
                    return new SubqueryApplyOp(
                        node,
                        child,
                        sub,
                        outerTable: table,
                        sharedOuterReader: sharedReader,
                        filterByExistsResult: filterByExists);
                }

            default:
                return null;
        }
    }

    private static IPhysicalOperator? BuildProjectOverChild(
        PhysicalPlanNode node,
        IPhysicalOperator child,
        BoundSelect bound,
        TableDefinition table,
        RowReader? sharedReader,
        int?[]? effectiveFieldTypes,
        ref BuildState state)
    {
        TupleSchema schema = node.OutputSchema ?? AccessPathSelector.BuildOutputSchema(bound);
        ImmutableArray<ExpressionProgram> progs = !node.ProjectionPrograms.IsDefaultOrEmpty
            ? node.ProjectionPrograms
            : AccessPathSelector.BuildProjectionPrograms(bound);
        if (state.UsesCovering && !state.ChildIsAggregate)
        {
            // Verify every projection is satisfied by covering index or constant without touching data pages.
            for (int i = 0; i < progs.Length; i++)
            {
                if (bound.ColumnList.Count > i && bound.ColumnList[i].ConditionalPlan is not null)
                {
                    child.Dispose();
                    return null;
                }
                if (progs[i].TryAsDirectColumn(out ColumnBinding cb)
                    && cb.Source == 0
                    && state.CoveringPhysicalToSlot is not null
                    && state.CoveringPhysicalToSlot.ContainsKey(cb.Column.PhysicalNumber))
                {
                    continue;
                }
                if (progs[i].IsConstant
                    && !progs[i].UsesSubqueries
                    && !progs[i].UsesDomainFunctions
                    && bound.ColumnList.Count > i
                    && bound.ColumnList[i].Root is { } constRoot
                    && (constRoot.Kind == SyntaxKind.Literal
                        || SemanticContractClassifier.ClassifySyntax(constRoot, bound.Sources, parameters: bound.Parameters) == EffectClass.PureTotal))
                {
                    continue;
                }
                child.Dispose();
                return null;
            }
        }
        bool useBaseReader = !state.UsesCovering && !state.ChildIsAggregate;
        IReadOnlyDictionary<int, int>? projCoveringMap = state.ChildIsAggregate ? null : state.CoveringPhysicalToSlot;
        state.CoveringPhysicalToSlot = null;
        state.ChildMaterializesValues = true;
        state.MaterializedWidth = progs.Length;
        return new ProjectOp(
            node,
            child,
            schema,
            progs,
            resultColumns: bound.ColumnList,
            effectiveFieldTypes: effectiveFieldTypes,
            table: useBaseReader ? table : null,
            sharedReader: useBaseReader ? sharedReader : null,
            coveringPhysicalToSlot: projCoveringMap,
            childCarriesComplexSlots: !state.ChildIsAggregate && state.HasComplexUnnest);
    }

    private static bool IsCoveringSubtree(PhysicalPlanNode node) =>
        node.Kind switch
        {
            PhysicalOperatorKind.CoveringIndexScan => true,
            PhysicalOperatorKind.Filter or PhysicalOperatorKind.Sort or PhysicalOperatorKind.TopNHeap =>
                !node.Children.IsDefaultOrEmpty && IsCoveringSubtree(node.Children[0]),
            _ => false,
        };

    private static bool AreFieldsCovered(IReadOnlyList<ColumnBinding> fields, IReadOnlyDictionary<int, int> coveringMap)
    {
        for (int i = 0; i < fields.Count; i++)
        {
            ColumnBinding fb = fields[i];
            if (fb.Source != 0 || !coveringMap.ContainsKey(fb.Column.PhysicalNumber))
            {
                return false;
            }
        }
        return true;
    }

    private static bool AreAggregateFieldsCovered(BoundSelect bound, IReadOnlyDictionary<int, int> coveringMap)
    {
        for (int k = 0; k < bound.Keys.Count; k++)
        {
            if (!AreFieldsCovered(bound.Keys[k].Fields, coveringMap))
            {
                return false;
            }
        }
        for (int a = 0; a < bound.Aggregates.Count; a++)
        {
            if (bound.Aggregates[a].Argument is { } arg && !AreFieldsCovered(arg.Fields, coveringMap))
            {
                return false;
            }
        }
        return true;
    }

    private static bool AreOrderFieldsCovered(BoundSelect bound, IReadOnlyDictionary<int, int> coveringMap)
    {
        for (int j = 0; j < bound.Order.Count; j++)
        {
            if (!AreFieldsCovered(bound.Order[j].Program.Fields, coveringMap))
            {
                return false;
            }
        }
        return true;
    }

    private static bool AllOrderKeysUseProjectedOutput(BoundSelect bound)
    {
        for (int j = 0; j < bound.Order.Count; j++)
        {
            if (bound.Order[j].OutputColumnIndex < 0)
            {
                return false;
            }
        }
        return true;
    }

    private static void ResolveOrderBindings(
        BoundSelect bound,
        TableDefinition table,
        RowReader? sharedReader,
        in BuildState state,
        out TableDefinition? orderTable,
        out RowReader? orderReader,
        out IReadOnlyDictionary<int, int>? coveringMap)
    {
        if (state.ChildIsAggregate)
        {
            orderTable = null;
            orderReader = null;
            coveringMap = null;
            return;
        }
        if (state.UsesCovering
            && state.CoveringPhysicalToSlot is not null
            && AreOrderFieldsCovered(bound, state.CoveringPhysicalToSlot))
        {
            orderTable = table;
            orderReader = null;
            coveringMap = state.CoveringPhysicalToSlot;
            return;
        }
        if (state.UsesCovering && state.CoveringPhysicalToSlot is null && AllOrderKeysUseProjectedOutput(bound))
        {
            orderTable = null;
            orderReader = null;
            coveringMap = null;
            return;
        }
        orderTable = table;
        orderReader = sharedReader;
        coveringMap = null;
    }

    /// <summary>
    /// Returns true when <see cref="StreamAggregateOp"/> can execute <paramref name="aggNode"/> in <c>O(1)</c> memory
    /// per group without hashing (either global ungrouped aggregation, or child delivers <c>GROUP BY</c> key order).
    /// </summary>
    internal static bool CanUseStreamAggregate(PhysicalPlanNode aggNode, PhysicalPlanNode childNode, BoundSelect bound)
    {
        if (bound.Keys.Count == 0)
        {
            return true;
        }
        if (aggNode.Contract.Order.HasOrderSensitiveAggregate)
        {
            return false;
        }
        OrderRequirement? groupReq = AccessPathSelector.TryBuildGroupKeysOrderRequirement(bound, aggNode.Contract.RepresentativeSpelling);
        return groupReq is not null
            && AccessPathSelector.IsStreamAggregateChildOrderCompatible(childNode, groupReq, bound);
    }

    /// <summary>
    /// Returns true when <see cref="StreamDistinctOp"/> can deduplicate <paramref name="distinctNode"/> in <c>O(1)</c>
    /// memory because the child's <see cref="PhysicalPlanNode.DeliveredOrder"/> already groups equal distinct keys.
    /// </summary>
    internal static bool CanUseStreamDistinct(PhysicalPlanNode distinctNode, PhysicalPlanNode childNode, BoundSelect bound)
    {
        if (bound.Predicate == SelectPredicate.DistinctRow
            || bound.IsRecordedDerivedMemoDistinct
            || bound.Grouped)
        {
            return false;
        }
        OrderRequirement? distReq = AccessPathSelector.TryBuildDistinctKeysOrderRequirement(bound, distinctNode.Contract.RepresentativeSpelling);
        return distReq is not null && childNode.DeliveredOrder.Satisfies(distReq);
    }
}

/// <summary>
/// Convenience helper for draining an executable <see cref="IPhysicalOperator"/> via pooled <see cref="RowBatch"/>
/// <see cref="IPhysicalOperator.PullBatch"/> calls on blocking/exhaust segments (Master Plan §5.3).
/// </summary>
public static class PhysicalPlanExecutor
{
    public static bool TryDrainBatched(
        IPhysicalOperator root,
        PhysicalExecutionContext context,
        int columnWidth,
        Action<RowBatch> onBatch,
        out SqlFailure? failure,
        int batchCapacity = RowBatch.DefaultCapacity,
        bool includeFlags = true,
        bool includeRowIds = false)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(onBatch);

        if (!root.Open(context, out failure))
        {
            return false;
        }

        var batch = new RowBatch(columnWidth, batchCapacity, includeFlags, includeRowIds);
        try
        {
            while (true)
            {
                PullStatus st = root.PullBatch(context, ref batch, out failure);
                if (st == PullStatus.Failure)
                {
                    return false;
                }
                if (st == PullStatus.End)
                {
                    return true;
                }
                onBatch(batch);
            }
        }
        finally
        {
            batch.Dispose();
        }
    }
}
