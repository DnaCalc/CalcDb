using System.Collections.Immutable;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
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
    bool UsesTopNHeap = false);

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
                    && (ReferenceEquals(node.PredicateProgram, bound.Having.Program)
                        || node.Detail.StartsWith("Filter(HAVING", StringComparison.OrdinalIgnoreCase)))
                {
                    return child;
                }
                ExpressionProgram? predProg = node.PredicateProgram ?? bound.Where?.Program;
                if (predProg is null || state.ChildPredicateAlreadyFused)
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
