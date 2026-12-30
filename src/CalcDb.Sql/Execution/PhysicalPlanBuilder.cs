using System.Collections.Immutable;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
using CalcDb.Values;

namespace CalcDb.Sql.Execution;

/// <summary>Summary metadata describing an instantiated Family 1 <see cref="IPhysicalOperator"/> pipeline.</summary>
public readonly record struct Family1PipelineInfo(
    PhysicalOperatorKind LeafKind,
    bool UsesIndexSeek,
    bool UsesCoveringIndexScan,
    bool UsesIndexOnlyExtrema,
    bool UsesComplexUnnest,
    bool MaterializesOutputRows,
    int? PhysicalIndexNumber,
    string SourceTableName);

/// <summary>
/// Compiles and instantiates live executable Family 1 <see cref="IPhysicalOperator"/> trees from an executable
/// <see cref="PhysicalPlanNode"/> (<c>TableScan</c>, <c>IndexSeek</c>, <c>MultiIndexSeek</c>,
/// <c>CoveringIndexScan</c>, <c>IndexOnlyExtrema</c> + <c>ComplexUnnest</c> + <c>Filter</c> + <c>Project</c>;
/// Master Plan §5.3).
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
        bool includeProjectOp = true)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(bound);
        ArgumentNullException.ThrowIfNull(database);

        operatorRoot = null;
        info = default;

        if (!IsFamily1PlanTree(root)
            || bound.Sources.Count != 1
            || bound.Sources[0].Subquery is not null
            || bound.Sources[0].Table is not { } table)
        {
            return false;
        }

        string tableName = bound.Sources[0].TableName;
        IReadOnlyDictionary<int, int>? coveringPhysicalToSlot = null;
        bool hasComplexUnnest = false;
        PhysicalOperatorKind leafKind = PhysicalOperatorKind.TableScan;
        bool usesIndexSeek = false;
        bool usesCovering = false;
        bool usesExtrema = false;
        int? physIdxNum = null;
        bool childPredicateAlreadyFused = false;

        IPhysicalOperator? built = BuildNode(
            root,
            bound,
            table,
            sharedReader,
            effectiveFieldTypes,
            includeProjectOp,
            ref coveringPhysicalToSlot,
            ref hasComplexUnnest,
            ref leafKind,
            ref usesIndexSeek,
            ref usesCovering,
            ref usesExtrema,
            ref physIdxNum,
            ref childPredicateAlreadyFused);

        if (built is null)
        {
            return false;
        }

        bool materializesOutput = usesCovering || usesExtrema || (includeProjectOp && root.Kind == PhysicalOperatorKind.Project);
        operatorRoot = built;
        info = new Family1PipelineInfo(
            LeafKind: leafKind,
            UsesIndexSeek: usesIndexSeek,
            UsesCoveringIndexScan: usesCovering,
            UsesIndexOnlyExtrema: usesExtrema,
            UsesComplexUnnest: hasComplexUnnest,
            MaterializesOutputRows: materializesOutput,
            PhysicalIndexNumber: physIdxNum,
            SourceTableName: tableName);
        return true;
    }

    private static IPhysicalOperator? BuildNode(
        PhysicalPlanNode node,
        BoundSelect bound,
        TableDefinition table,
        RowReader? sharedReader,
        int?[]? effectiveFieldTypes,
        bool includeProjectOp,
        ref IReadOnlyDictionary<int, int>? coveringPhysicalToSlot,
        ref bool hasComplexUnnest,
        ref PhysicalOperatorKind leafKind,
        ref bool usesIndexSeek,
        ref bool usesCovering,
        ref bool usesExtrema,
        ref int? physIdxNum,
        ref bool childPredicateAlreadyFused)
    {
        switch (node.Kind)
        {
            case PhysicalOperatorKind.TableScan:
            {
                leafKind = PhysicalOperatorKind.TableScan;
                IReadOnlyList<ComplexValueExpansion> complex = !node.ComplexExpansions.IsDefaultOrEmpty
                    ? node.ComplexExpansions
                    : bound.ComplexExpansionList;
                bool attachComplex = complex.Count > 0;
                // When ComplexUnnest is active, predicate runs AFTER unnesting (complex slots must be populated first!).
                ExpressionProgram? fusedPred = attachComplex ? null : node.PredicateProgram;
                if (fusedPred is not null)
                {
                    childPredicateAlreadyFused = true;
                }
                IPhysicalOperator scan = new TableScanOp(node, table, predicateProgram: fusedPred, sharedReader: sharedReader);
                if (attachComplex)
                {
                    hasComplexUnnest = true;
                    var unnestMeta = node with { Kind = PhysicalOperatorKind.ComplexUnnest, SegmentId = $"complex-unnest:{node.OperatorId}" };
                    scan = new ComplexUnnestOp(unnestMeta, scan, table, complex, sharedParentReader: sharedReader);
                    if (node.PredicateProgram is { } postPred)
                    {
                        childPredicateAlreadyFused = true;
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
                leafKind = PhysicalOperatorKind.IndexSeek;
                physIdxNum = idxNum;
                usesIndexSeek = !node.SeekBounds.IsDefaultOrEmpty;
                bool sortByRowId = node.DeliveredOrder.Kind == PhysicalOrderKind.StorageOrder;
                ExpressionProgram? fusedPred = node.PredicateProgram;
                if (fusedPred is not null)
                {
                    childPredicateAlreadyFused = true;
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
                leafKind = PhysicalOperatorKind.MultiIndexSeek;
                physIdxNum = idxNum;
                usesIndexSeek = true;
                ExpressionProgram? fusedPred = node.PredicateProgram;
                if (fusedPred is not null)
                {
                    childPredicateAlreadyFused = true;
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
                coveringPhysicalToSlot = map;
                leafKind = PhysicalOperatorKind.CoveringIndexScan;
                physIdxNum = idxNum;
                usesCovering = true;
                usesIndexSeek = !node.SeekBounds.IsDefaultOrEmpty;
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
                leafKind = PhysicalOperatorKind.IndexOnlyExtrema;
                physIdxNum = idxNum;
                usesExtrema = true;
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
                    node.Children[0],
                    bound,
                    table,
                    sharedReader,
                    effectiveFieldTypes,
                    includeProjectOp,
                    ref coveringPhysicalToSlot,
                    ref hasComplexUnnest,
                    ref leafKind,
                    ref usesIndexSeek,
                    ref usesCovering,
                    ref usesExtrema,
                    ref physIdxNum,
                    ref childPredicateAlreadyFused);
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
                hasComplexUnnest = true;
                return new ComplexUnnestOp(node, child, table, complex, sharedParentReader: sharedReader);
            }

            case PhysicalOperatorKind.Filter:
            {
                IPhysicalOperator? child = BuildNode(
                    node.Children[0],
                    bound,
                    table,
                    sharedReader,
                    effectiveFieldTypes,
                    includeProjectOp,
                    ref coveringPhysicalToSlot,
                    ref hasComplexUnnest,
                    ref leafKind,
                    ref usesIndexSeek,
                    ref usesCovering,
                    ref usesExtrema,
                    ref physIdxNum,
                    ref childPredicateAlreadyFused);
                if (child is null)
                {
                    return null;
                }
                ExpressionProgram? predProg = node.PredicateProgram ?? bound.Where?.Program;
                if (predProg is null || childPredicateAlreadyFused)
                {
                    return child;
                }
                // CoveringIndexScan cannot run a base-field FilterOp without touching data pages — bail to caller.
                if (usesCovering && predProg.Fields.Count > 0)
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
                    childCarriesComplexSlots: hasComplexUnnest);
            }

            case PhysicalOperatorKind.Project:
            {
                IPhysicalOperator? child = BuildNode(
                    node.Children[0],
                    bound,
                    table,
                    sharedReader,
                    effectiveFieldTypes,
                    includeProjectOp,
                    ref coveringPhysicalToSlot,
                    ref hasComplexUnnest,
                    ref leafKind,
                    ref usesIndexSeek,
                    ref usesCovering,
                    ref usesExtrema,
                    ref physIdxNum,
                    ref childPredicateAlreadyFused);
                if (child is null)
                {
                    return null;
                }
                if (!includeProjectOp && !usesCovering)
                {
                    return child;
                }
                TupleSchema schema = node.OutputSchema ?? AccessPathSelector.BuildOutputSchema(bound);
                ImmutableArray<ExpressionProgram> progs = !node.ProjectionPrograms.IsDefaultOrEmpty
                    ? node.ProjectionPrograms
                    : AccessPathSelector.BuildProjectionPrograms(bound);
                if (usesCovering)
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
                            && coveringPhysicalToSlot is not null
                            && coveringPhysicalToSlot.ContainsKey(cb.Column.PhysicalNumber))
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
                return new ProjectOp(
                    node,
                    child,
                    schema,
                    progs,
                    resultColumns: bound.ColumnList,
                    effectiveFieldTypes: effectiveFieldTypes,
                    table: usesCovering ? null : table,
                    sharedReader: usesCovering ? null : sharedReader,
                    coveringPhysicalToSlot: coveringPhysicalToSlot,
                    childCarriesComplexSlots: hasComplexUnnest);
            }

            default:
                return null;
        }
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
