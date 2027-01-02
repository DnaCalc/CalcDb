using System.Collections.Immutable;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Sql.Execution;
using CalcDb.Sql.Specialization;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Planning;

/// <summary>Candidate access path evaluated and priced by <see cref="AccessPathSelector"/> (II-11 §33, W-14 Phase 2).</summary>
public sealed record AccessPathCandidate(
    PhysicalOperatorKind Kind,
    PhysicalIndex? Index,
    IndexStatistics? IndexStats,
    bool ReverseTraversal,
    double EstimatedRows,
    EstimatedOperationCounts Counts,
    SqlCostBreakdown Cost,
    PhysicalOrderProperty DeliveredOrder,
    string Detail,
    int MultiSeekKeyCount = 0,
    int MatchedPrefixColumns = 0,
    bool HasRangeBound = false,
    bool HasResidualPredicates = false,
    IndexExtremaKind? ExtremaKind = null,
    int? ExtremaColumnPhysicalNumber = null,
    ImmutableArray<SargableBoundSpec> SeekBounds = default);

/// <summary>Result of access path selection with the winning candidate, all evaluated alternatives, and rewrite decisions.</summary>
public sealed record AccessPathSelectionResult(
    AccessPathCandidate Selected,
    IReadOnlyList<AccessPathCandidate> Candidates,
    IReadOnlyList<RewriteDecision> Decisions);

/// <summary>
/// Cost-based single-table access path selector, sort-elimination prover, and unified physical planner
/// reusing <see cref="SqlCostModel"/> and <see cref="CatalogStatisticsProvider"/> (Book v1.3 II-11 §§33–34,
/// T-SQL-13..18, T-SQL-35..37, W-14 Phase 2).
/// </summary>
public sealed class AccessPathSelector
{
    private readonly CatalogStatisticsProvider _stats;
    private readonly SqlCostModel _costModel;

    public AccessPathSelector(
        CatalogStatisticsProvider? stats = null,
        SqlCostModel? costModel = null)
    {
        _stats = stats ?? new CatalogStatisticsProvider();
        _costModel = costModel ?? new SqlCostModel();
    }

    public CatalogStatisticsProvider Statistics => _stats;
    public SqlCostModel CostModel => _costModel;

    /// <summary>
    /// Compiles an <see cref="OptimizedLogicalPlan"/> into a cost-optimized <see cref="PhysicalPlan"/>,
    /// selecting optimal access paths, index-only extrema, sort elimination, and tie-preserving Top-N heaps.
    /// </summary>
    public PhysicalPlan Plan(
        OptimizedLogicalPlan optimized,
        WorkloadFamily workloadFamily = WorkloadFamily.BulkSqlResidentOrSpilled,
        CalibratedUnitCosts? customUnitCosts = null,
        long planGeneration = 1)
    {
        ArgumentNullException.ThrowIfNull(optimized);
        CalibratedUnitCosts unitCosts = customUnitCosts ?? CalibratedUnitCosts.DefaultFor(workloadFamily);
        var decisions = new List<RewriteDecision>(optimized.RewriteDecisions);
        int nextOpId = 1;

        PhysicalPlanNode root = LowerNode(
            optimized.Plan.Root,
            optimized.Plan.BoundSelect,
            unitCosts,
            ref nextOpId,
            decisions);

        return new PhysicalPlan(root, optimized, workloadFamily, decisions, planGeneration);
    }

    internal PhysicalPlanNode LowerSubtree(
        LogicalNode node,
        BoundSelect bound,
        CalibratedUnitCosts unitCosts,
        ref int nextOpId,
        List<RewriteDecision> decisions) =>
        LowerNode(node, bound, unitCosts, ref nextOpId, decisions);

    /// <summary>
    /// Evaluates and prices all semantically admissible access paths for a <see cref="LogicalScan"/>:
    /// <c>TableScan</c>, <c>IndexSeek</c> (composite prefix + trailing range), <c>MultiIndexSeek</c> (<c>IN</c>/<c>OR</c>),
    /// and lossless <c>CoveringIndexScan</c> (strictly gated on <see cref="ProvenanceRequirement.None"/>, non-lossy
    /// columns, and non-<c>IgnoreNulls</c> indexes).
    /// </summary>
    public AccessPathSelectionResult SelectScanPath(
        LogicalScan scan,
        BoundSelect bound,
        OrderRequirement desiredOrder,
        CalibratedUnitCosts unitCosts,
        int operatorId,
        ImmutableArray<LogicalPredicate> extraFilterPredicates = default)
    {
        TableDefinition table = scan.Table;
        TableStatistics tableStats = _stats.GetTableStatistics(scan.TableName, table);
        ImmutableArray<LogicalPredicate> effectivePredicates = extraFilterPredicates.IsDefaultOrEmpty
            ? scan.PushedPredicates
            : scan.PushedPredicates.IsDefaultOrEmpty
                ? extraFilterPredicates
                : scan.PushedPredicates.AddRange(extraFilterPredicates);

        double totalRows = Math.Max(1.0, tableStats.RowCount);
        double selectivity = _stats.EstimatePredicatesSelectivity(effectivePredicates, bound.Sources, _ => tableStats);
        double estOutputRows = tableStats.RowCount == 0 ? 0.0 : Math.Max(1.0, totalRows * selectivity);

        var candidates = new List<AccessPathCandidate>(8);
        var decisions = new List<RewriteDecision>(4);

        // 1. Always-admissible baseline: TableScan
        var scanCounts = new EstimatedOperationCounts(
            NativePageReads: tableStats.EstimatedDataPages,
            BytesDecodedOrCopied: totalRows * tableStats.EstimatedAverageRowBytes,
            ScalarVisits: totalRows * Math.Max(1, effectivePredicates.Length),
            ComparisonOrHashProbes: totalRows * effectivePredicates.Length,
            TempIoBytes: 0,
            AllocationRetentionBytes: tableStats.EstimatedAverageRowBytes,
            SynchronizationCrossings: 0,
            PlanConstructionUnits: 0.25);
        SqlCostBreakdown scanCost = _costModel.Estimate(scanCounts, unitCosts);
        candidates.Add(new AccessPathCandidate(
            Kind: PhysicalOperatorKind.TableScan,
            Index: null,
            IndexStats: null,
            ReverseTraversal: false,
            EstimatedRows: estOutputRows,
            Counts: scanCounts,
            Cost: scanCost,
            DeliveredOrder: PhysicalOrderProperty.Storage,
            Detail: effectivePredicates.IsDefaultOrEmpty ? "full-scan" : $"full-scan, preds={effectivePredicates.Length}"));

        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;

        // Pre-analyze single-table predicates (literal, parameterized, and column-free PureTotal expressions)
        // for index seek, multi-seek (IN / OR), and covering eligibility (Book II-11 §3, W-14 C-3).
        var eqCols = new HashSet<int>();
        var rangeCols = new HashSet<int>();
        var multiSeekCols = new Dictionary<int, int>(); // physColNum -> distinct key count
        var eqBoundsByCol = new Dictionary<int, List<SargableBoundSpec>>();
        var rangeBoundsByCol = new Dictionary<int, List<SargableBoundSpec>>();
        var multiSeekBoundsByCol = new Dictionary<int, List<SargableBoundSpec>>();
        bool hasNullCheckPred = false;
        ExtractPredicateColumnConstraints(
            effectivePredicates,
            scan.SourceSlot,
            table,
            bound,
            eqCols,
            rangeCols,
            multiSeekCols,
            eqBoundsByCol,
            rangeBoundsByCol,
            multiSeekBoundsByCol,
            ref hasNullCheckPred);

        bool canCover = scan.Contract.AllowsCoveringIndexScan
            && scan.RequiredColumnOrdinals.Count > 0;

        // 2. Evaluate each physical index for IndexSeek, MultiIndexSeek, and CoveringIndexScan
        for (int i = 0; i < table.PhysicalIndexes.Count; i++)
        {
            PhysicalIndex pi = table.PhysicalIndexes[i];
            if (pi.Columns.Count == 0)
            {
                continue;
            }
            IndexStatistics? idxStats = i < tableStats.Indexes.Length ? tableStats.Indexes[i] : null;
            bool ignoreNulls = pi.IgnoreNulls(idxRules);

            // CRITICAL GUARD (Book v1.3 II-11 §3.1, T-SQL-15, Gate 4 m-6):
            // Refuse IgnoreNulls indexes uniformly (matching CompositeIndexSeek.cs:348) so NULL-key rows are never omitted!
            if (ignoreNulls)
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.FieldParameterComparisonToIndexRange,
                    operatorId,
                    Admitted: false,
                    RewriteIneligibilityReason.UnprovedNullOrRowCoverage,
                    $"Withheld IgnoreNulls index #{pi.Number} on {scan.TableName}: omits NULL-key rows (T-SQL-15)."));
                continue;
            }

            // Check composite prefix equality + trailing range match
            int matchedPrefix = 0;
            bool hasTrailingRange = false;
            for (int c = 0; c < pi.Columns.Count; c++)
            {
                int physCol = pi.Columns[c].PhysicalNumber;
                if (eqCols.Contains(physCol))
                {
                    matchedPrefix++;
                }
                else if (rangeCols.Contains(physCol))
                {
                    hasTrailingRange = true;
                    break;
                }
                else
                {
                    break;
                }
            }

            // Verify Text-key sort order capability for any Text/Memo leading column used in seek/order
            DatabaseCollation? dbCollation = bound.Context.DatabaseOrder as DatabaseCollation;
            ColumnDescriptor? leadCol = CatalogStatisticsProvider.FindColumnByPhysicalNumber(table, pi.Columns[0].PhysicalNumber);
            bool leadIsText = leadCol is not null && IndexKeys.IsText(leadCol.TypeCode);
            bool leadSortSupported = !leadIsText || IsSupportedTextSortForSeek(leadCol!);

            // Check if index covers ALL required columns losslessly (NEVER Text/Memo/Binary/OLE/Numeric!)
            bool coversAllRequired = canCover
                && IndexCoversRequiredColumnsLosslessly(table, pi, scan.RequiredColumnOrdinals);

            if (canCover && !coversAllRequired && IndexContainsAllRequiredColumns(table, pi, scan.RequiredColumnOrdinals))
            {
                // Index structurally has the columns, but at least one column is LOSSY (e.g. Text/Memo)!
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.FieldParameterComparisonToIndexRange,
                    operatorId,
                    Admitted: false,
                    RewriteIneligibilityReason.UnprovedTextRange,
                    $"Withheld CoveringIndexScan on {scan.TableName}.Idx#{pi.Number}: lossy Text/Memo/non-fixed index key cannot be reconstructed."));
            }

            double treeHeight = idxStats?.EstimatedBTreeHeight ?? 2.0;
            double leafPages = idxStats?.EstimatedLeafPages ?? Math.Max(1.0, tableStats.EstimatedDataPages * 0.25);

            // Check if desiredOrder matches this index (forward or reverse), validating all participating columns (Gate 4 M-2).
            bool reverseForOrder = false;
            PhysicalOrderProperty indexOrder = BuildIndexOrderProperty(table, pi, scan.SourceSlot, reversed: false, dbCollation);
            if (desiredOrder.Kind == OrderRequirementKind.ExplicitOrderBy
                && !indexOrder.Satisfies(desiredOrder))
            {
                PhysicalOrderProperty revOrder = BuildIndexOrderProperty(table, pi, scan.SourceSlot, reversed: true, dbCollation);
                if (revOrder.Satisfies(desiredOrder))
                {
                    indexOrder = revOrder;
                    reverseForOrder = true;
                }
            }

            // 2a. Composite IndexSeek (and Covering IndexSeek!)
            if ((matchedPrefix > 0 || hasTrailingRange) && leadSortSupported)
            {
                ImmutableArray<SargableBoundSpec> seekBounds = CollectMatchedSeekBounds(
                    pi, matchedPrefix, hasTrailingRange, eqBoundsByCol, rangeBoundsByCol);
                bool hasParamBound = !seekBounds.IsDefaultOrEmpty && seekBounds.Any(static b => b.IsParameter);
                string paramSuffix = hasParamBound ? ", param" : "";
                bool hasBothRangeBounds = hasTrailingRange && HasBothLowerAndUpperRangeBounds(
                    pi.Columns[matchedPrefix].PhysicalNumber, rangeBoundsByCol);

                double seekSelectivity = EstimateIndexSeekSelectivity(matchedPrefix, hasTrailingRange, idxStats, totalRows, hasBothRangeBounds);
                double seekRows = tableStats.RowCount == 0 ? 0.0 : Math.Max(1.0, totalRows * seekSelectivity);
                double indexPagesRead = treeHeight + Math.Max(1.0, leafPages * seekSelectivity);
                bool isUniquePointLookup = idxStats is { IsUnique: true } && matchedPrefix >= pi.Columns.Count;
                bool requireStorage = desiredOrder.Kind == OrderRequirementKind.ExactStorageOrder
                    || desiredOrder.HasOrderSensitiveAggregate;

                if (coversAllRequired)
                {
                    // Covering Index Scan/Seek: ZERO heap data page reads!
                    // A unique full-key point lookup yields <= 1 row, which trivially satisfies StorageOrder too.
                    PhysicalOrderProperty covOrder = isUniquePointLookup && requireStorage
                        ? PhysicalOrderProperty.Storage
                        : indexOrder;
                    var covCounts = new EstimatedOperationCounts(
                        NativePageReads: indexPagesRead,
                        BytesDecodedOrCopied: seekRows * (pi.Columns.Count * 8.0),
                        ScalarVisits: seekRows,
                        ComparisonOrHashProbes: treeHeight * 8.0 + seekRows,
                        TempIoBytes: 0,
                        AllocationRetentionBytes: 64,
                        SynchronizationCrossings: 0,
                        PlanConstructionUnits: 0.4);
                    candidates.Add(new AccessPathCandidate(
                        Kind: PhysicalOperatorKind.CoveringIndexScan,
                        Index: pi,
                        IndexStats: idxStats,
                        ReverseTraversal: reverseForOrder,
                        EstimatedRows: seekRows,
                        Counts: covCounts,
                        Cost: _costModel.Estimate(covCounts, unitCosts),
                        DeliveredOrder: covOrder,
                        Detail: $"covering-seek idx#{pi.Number}(prefix={matchedPrefix}, range={hasTrailingRange}{paramSuffix})",
                        MatchedPrefixColumns: matchedPrefix,
                        HasRangeBound: hasTrailingRange,
                        HasResidualPredicates: effectivePredicates.Length > matchedPrefix + (hasTrailingRange ? 1 : 0),
                        SeekBounds: seekBounds));
                }

                // Emit RowId-sorted IndexSeek when not covered OR when CoveringIndexScan cannot satisfy ExactStorageOrder.
                if (!coversAllRequired || (requireStorage && !isUniquePointLookup))
                {
                    // Non-covering IndexSeek: index descent + leaf scan + heap RowId lookups.
                    // When ExactStorageOrder or HasOrderSensitiveAggregate is required, candidate RowIds are sorted
                    // in (Page, Row) storage order (matching CompositeIndexSeek / MultiIndexSeekOp), delivering StorageOrder!
                    bool sortCandidatesByRowId = requireStorage;
                    double rowIdSortProbes = sortCandidatesByRowId && seekRows > 1.0
                        ? seekRows * Math.Log2(seekRows)
                        : 0.0;
                    double heapPages = Math.Min(tableStats.EstimatedDataPages, seekRows);
                    var seekCounts = new EstimatedOperationCounts(
                        NativePageReads: indexPagesRead + heapPages,
                        BytesDecodedOrCopied: seekRows * tableStats.EstimatedAverageRowBytes,
                        ScalarVisits: seekRows * Math.Max(1, effectivePredicates.Length),
                        ComparisonOrHashProbes: treeHeight * 8.0 + seekRows + rowIdSortProbes,
                        TempIoBytes: 0,
                        AllocationRetentionBytes: tableStats.EstimatedAverageRowBytes + (sortCandidatesByRowId ? seekRows * 8.0 : 0.0),
                        SynchronizationCrossings: 0,
                        PlanConstructionUnits: 0.4);
                    candidates.Add(new AccessPathCandidate(
                        Kind: PhysicalOperatorKind.IndexSeek,
                        Index: pi,
                        IndexStats: idxStats,
                        ReverseTraversal: sortCandidatesByRowId ? false : reverseForOrder,
                        EstimatedRows: seekRows,
                        Counts: seekCounts,
                        Cost: _costModel.Estimate(seekCounts, unitCosts),
                        DeliveredOrder: sortCandidatesByRowId ? PhysicalOrderProperty.Storage : indexOrder,
                        Detail: $"seek idx#{pi.Number}(prefix={matchedPrefix}, range={hasTrailingRange}{(sortCandidatesByRowId ? ", sort=RowId" : "")}{paramSuffix})",
                        MatchedPrefixColumns: matchedPrefix,
                        HasRangeBound: hasTrailingRange,
                        HasResidualPredicates: effectivePredicates.Length > matchedPrefix + (hasTrailingRange ? 1 : 0),
                        SeekBounds: seekBounds));
                }
            }

            // 2b. MultiIndexSeek for `IN (v1..vk)` or `col = v1 OR col = v2 ...` on leading column (non-IgnoreNulls!)
            int leadPhys = pi.Columns[0].PhysicalNumber;
            if (leadSortSupported && multiSeekCols.TryGetValue(leadPhys, out int keyCount) && keyCount >= 2)
            {
                ImmutableArray<SargableBoundSpec> multiBounds = multiSeekBoundsByCol.TryGetValue(leadPhys, out List<SargableBoundSpec>? mb)
                    ? [.. mb]
                    : ImmutableArray<SargableBoundSpec>.Empty;
                bool hasParamMulti = !multiBounds.IsDefaultOrEmpty && multiBounds.Any(static b => b.IsParameter);

                double perKeySel = idxStats is not null && idxStats.EstimatedNdv > 0
                    ? Math.Clamp(1.0 / idxStats.EstimatedNdv, 1e-6, 1.0)
                    : Math.Clamp(1.0 / Math.Max(10.0, totalRows), 1e-6, 1.0);
                double multiSel = Math.Clamp(keyCount * perKeySel, 0.0, 1.0);
                double multiRows = tableStats.RowCount == 0 ? 0.0 : Math.Max(1.0, totalRows * multiSel);
                double indexPagesRead = keyCount * treeHeight + Math.Max(1.0, leafPages * multiSel);
                double heapPages = coversAllRequired ? 0.0 : Math.Min(tableStats.EstimatedDataPages, multiRows);

                var multiCounts = new EstimatedOperationCounts(
                    NativePageReads: indexPagesRead + heapPages,
                    BytesDecodedOrCopied: multiRows * (coversAllRequired ? pi.Columns.Count * 8.0 : tableStats.EstimatedAverageRowBytes),
                    ScalarVisits: multiRows,
                    ComparisonOrHashProbes: keyCount * treeHeight * 8.0 + multiRows * 2.0, // includes RowId dedup hash
                    TempIoBytes: 0,
                    AllocationRetentionBytes: multiRows * 16.0, // RowId dedup set
                    SynchronizationCrossings: 0,
                    PlanConstructionUnits: 0.6);
                candidates.Add(new AccessPathCandidate(
                    Kind: PhysicalOperatorKind.MultiIndexSeek,
                    Index: pi,
                    IndexStats: idxStats,
                    ReverseTraversal: false,
                    EstimatedRows: multiRows,
                    Counts: multiCounts,
                    Cost: _costModel.Estimate(multiCounts, unitCosts),
                    DeliveredOrder: PhysicalOrderProperty.Storage, // sorted/deduped by RowId
                    Detail: $"multi-seek idx#{pi.Number}(keys={keyCount}, dedup=RowId{(hasParamMulti ? ", param" : "")})",
                    MultiSeekKeyCount: keyCount,
                    SeekBounds: multiBounds));
            }

            // 2c. Full CoveringIndexScan (no seek predicate, or non-leading covering scan) when lossless & cheaper than TableScan
            if (coversAllRequired && matchedPrefix == 0 && !hasTrailingRange)
            {
                var fullCovCounts = new EstimatedOperationCounts(
                    NativePageReads: leafPages,
                    BytesDecodedOrCopied: totalRows * (pi.Columns.Count * 8.0),
                    ScalarVisits: totalRows,
                    ComparisonOrHashProbes: totalRows * Math.Max(1, effectivePredicates.Length),
                    TempIoBytes: 0,
                    AllocationRetentionBytes: 64,
                    SynchronizationCrossings: 0,
                    PlanConstructionUnits: 0.35);
                candidates.Add(new AccessPathCandidate(
                    Kind: PhysicalOperatorKind.CoveringIndexScan,
                    Index: pi,
                    IndexStats: idxStats,
                    ReverseTraversal: reverseForOrder,
                    EstimatedRows: estOutputRows,
                    Counts: fullCovCounts,
                    Cost: _costModel.Estimate(fullCovCounts, unitCosts),
                    DeliveredOrder: indexOrder,
                    Detail: $"covering-scan idx#{pi.Number}(lossless, cols={pi.Columns.Count})"));
            }

            // 2d. Order-satisfying IndexScan:
            //   - ExplicitOrderBy: avoids O(N log N) Sort cost!
            //   - ExactIndexOrder (e.g. unfiltered Dynaset PK order per r-q105, Gate 4 M-4): satisfies required index order!
            bool satisfiesRequiredIndexOrder = desiredOrder.Kind == OrderRequirementKind.ExactIndexOrder
                && pi.Number == desiredOrder.RequiredPhysicalIndexNumber
                && indexOrder.Satisfies(desiredOrder);
            bool satisfiesExplicitOrderBy = desiredOrder.Kind == OrderRequirementKind.ExplicitOrderBy
                && leadSortSupported
                && indexOrder.Satisfies(desiredOrder);
            if ((satisfiesExplicitOrderBy || satisfiesRequiredIndexOrder)
                && matchedPrefix == 0 && !hasTrailingRange && !coversAllRequired)
            {
                var ordScanCounts = new EstimatedOperationCounts(
                    NativePageReads: leafPages + tableStats.EstimatedDataPages,
                    BytesDecodedOrCopied: totalRows * tableStats.EstimatedAverageRowBytes,
                    ScalarVisits: totalRows,
                    ComparisonOrHashProbes: totalRows,
                    TempIoBytes: 0,
                    AllocationRetentionBytes: tableStats.EstimatedAverageRowBytes,
                    SynchronizationCrossings: 0,
                    PlanConstructionUnits: 0.45);
                candidates.Add(new AccessPathCandidate(
                    Kind: PhysicalOperatorKind.IndexSeek,
                    Index: pi,
                    IndexStats: idxStats,
                    ReverseTraversal: reverseForOrder,
                    EstimatedRows: estOutputRows,
                    Counts: ordScanCounts,
                    Cost: _costModel.Estimate(ordScanCounts, unitCosts),
                    DeliveredOrder: indexOrder,
                    Detail: $"ordered-index-scan idx#{pi.Number}({(reverseForOrder ? "DESC" : "ASC")})"));
            }
        }

        // Select lowest-cost admissible candidate (preserving ExactIndexOrder / ExactStorageOrder when required!)
        AccessPathCandidate best = SelectLowestCostCandidate(candidates, desiredOrder, unitCosts);

        if (best.Kind is PhysicalOperatorKind.IndexSeek or PhysicalOperatorKind.MultiIndexSeek or PhysicalOperatorKind.CoveringIndexScan)
        {
            decisions.Add(new RewriteDecision(
                RewriteRuleId.FieldParameterComparisonToIndexRange,
                operatorId,
                Admitted: true,
                RewriteIneligibilityReason.None,
                $"Selected {best.Kind} ({best.Detail}, estCost={best.Cost.TotalNetCost:0.##} vs scan={scanCost.TotalNetCost:0.##})."));
        }

        return new AccessPathSelectionResult(best, candidates, decisions);
    }

    /// <summary>
    /// Evaluates whether a single-table ungrouped <see cref="LogicalAggregate"/> (<c>MIN(col)</c>, <c>MAX(col)</c>,
    /// or <c>COUNT(*)</c>) can be resolved via <c>IndexOnlyExtrema</c> without reading base data pages (II-11 §33).
    /// </summary>
    public AccessPathCandidate? TrySelectIndexOnlyExtrema(
        LogicalAggregate agg,
        LogicalScan scan,
        BoundSelect bound,
        CalibratedUnitCosts unitCosts,
        int operatorId,
        List<RewriteDecision> decisions)
    {
        if (agg.HasExplicitGroupBy
            || bound.Having is not null
            || bound.HavingPreFilter is not null
            || agg.Aggregates.Length != 1
            || agg.Contract.Provenance.RequiresBaseRowIds
            || bound.Sources.Count != 1
            || bound.Sources[0].Subquery is not null)
        {
            return null;
        }

        LogicalAggregateItem item = agg.Aggregates[0];
        TableDefinition table = scan.Table;
        TableStatistics tableStats = _stats.GetTableStatistics(scan.TableName, table);
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;

        // Case 1: COUNT(*) with no predicates (or pure index-only range? Phase 2 handles predicate-free COUNT(*) directly via non-IgnoreNulls index!)
        if (string.Equals(item.KindName, nameof(AggregateKind.CountRows), StringComparison.Ordinal)
            && scan.PushedPredicates.IsDefaultOrEmpty
            && bound.Where is null)
        {
            // CRITICAL GUARD: NEVER use an IgnoreNulls index for COUNT(*) because IgnoreNulls omits NULL-key rows!
            PhysicalIndex? bestCountIdx = null;
            IndexStatistics? bestCountStats = null;
            for (int i = 0; i < table.PhysicalIndexes.Count; i++)
            {
                PhysicalIndex pi = table.PhysicalIndexes[i];
                if (pi.IgnoreNulls(idxRules))
                {
                    continue;
                }
                IndexStatistics? st = i < tableStats.Indexes.Length ? tableStats.Indexes[i] : null;
                if (bestCountIdx is null || (st?.EstimatedLeafPages ?? double.MaxValue) < (bestCountStats?.EstimatedLeafPages ?? double.MaxValue))
                {
                    bestCountIdx = pi;
                    bestCountStats = st;
                }
            }

            if (bestCountIdx is not null)
            {
                double leafPages = bestCountStats?.EstimatedLeafPages ?? 1.0;
                var counts = new EstimatedOperationCounts(
                    NativePageReads: leafPages,
                    BytesDecodedOrCopied: 0,
                    ScalarVisits: Math.Max(1.0, tableStats.RowCount) * 0.1,
                    ComparisonOrHashProbes: 0,
                    TempIoBytes: 0,
                    AllocationRetentionBytes: 32,
                    SynchronizationCrossings: 0,
                    PlanConstructionUnits: 0.3);
                SqlCostBreakdown cost = _costModel.Estimate(counts, unitCosts);
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.FieldParameterComparisonToIndexRange,
                    operatorId,
                    Admitted: true,
                    RewriteIneligibilityReason.None,
                    $"Selected IndexOnlyExtrema(COUNT(*)) over non-IgnoreNulls idx#{bestCountIdx.Number} (0 data page fetches)."));
                return new AccessPathCandidate(
                    Kind: PhysicalOperatorKind.IndexOnlyExtrema,
                    Index: bestCountIdx,
                    IndexStats: bestCountStats,
                    ReverseTraversal: false,
                    EstimatedRows: 1.0,
                    Counts: counts,
                    Cost: cost,
                    DeliveredOrder: PhysicalOrderProperty.Unordered,
                    Detail: $"index-only COUNT(*) via idx#{bestCountIdx.Number}",
                    ExtremaKind: IndexExtremaKind.CountStar);
            }
            return null;
        }

        // Case 2: MIN(col) or MAX(col) over a single lossless indexed column (unfiltered, or with leading prefix equality)
        bool isMin = string.Equals(item.KindName, nameof(AggregateKind.Min), StringComparison.Ordinal);
        bool isMax = string.Equals(item.KindName, nameof(AggregateKind.Max), StringComparison.Ordinal);
        if ((!isMin && !isMax) || item.SourceSlot != scan.SourceSlot || item.SourceColumnPhysicalNumber < 0)
        {
            return null;
        }

        ColumnDescriptor? targetCol = CatalogStatisticsProvider.FindColumnByPhysicalNumber(table, item.SourceColumnPhysicalNumber);
        if (targetCol is null || !CatalogStatisticsProvider.IsLosslessCoveringColumn(targetCol))
        {
            // Lossy Text/Memo MIN/MAX MUST NOT reconstruct text from index keys!
            if (targetCol is not null && IndexKeys.IsText(targetCol.TypeCode))
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.FieldParameterComparisonToIndexRange,
                    operatorId,
                    Admitted: false,
                    RewriteIneligibilityReason.UnprovedTextRange,
                    $"Withheld IndexOnlyExtrema({item.KindName}({targetCol.Name})): Text/Memo index keys are lossy and cannot reconstruct exact casing/spelling."));
            }
            return null;
        }

        // Collect exact encodable Binary(Equal) predicates on leading prefix columns (Gate 4 M-1: no duplicate cols, no non-encodable literals!)
        var eqLiterals = new Dictionary<int, SyntaxNode>();
        if (!scan.PushedPredicates.IsDefaultOrEmpty)
        {
            for (int i = 0; i < scan.PushedPredicates.Length; i++)
            {
                SyntaxNode p = scan.PushedPredicates[i].Syntax;
                if (scan.PushedPredicates[i].Effect != EffectClass.PureTotal
                    || p.Kind != SyntaxKind.Binary
                    || p.Operation != ScalarOperation.Equal
                    || p.Left is null || p.Right is null)
                {
                    return null;
                }
                ColumnDescriptor? col = null;
                SyntaxNode? lit = null;
                if (TryResolveScanColumn(p.Left, scan.SourceSlot, bound.Sources, out ColumnDescriptor? lc) && lc is not null
                    && p.Right.Kind is SyntaxKind.Literal or SyntaxKind.Unary)
                {
                    col = lc;
                    lit = p.Right;
                }
                else if (TryResolveScanColumn(p.Right, scan.SourceSlot, bound.Sources, out ColumnDescriptor? rc) && rc is not null
                    && p.Left.Kind is SyntaxKind.Literal or SyntaxKind.Unary)
                {
                    col = rc;
                    lit = p.Left;
                }
                if (col is null || lit is null || (lit.Kind == SyntaxKind.Literal && lit.Literal == LiteralKind.Null))
                {
                    return null;
                }
                if (!eqLiterals.TryAdd(col.PhysicalNumber, lit))
                {
                    return null; // Duplicate equality on same column
                }
            }
        }

        Span<byte> testKeyBuf = stackalloc byte[520];
        for (int i = 0; i < table.PhysicalIndexes.Count; i++)
        {
            PhysicalIndex pi = table.PhysicalIndexes[i];
            if (pi.Columns.Count == 0)
            {
                continue;
            }
            // Match either:
            // (a) unfiltered MIN/MAX on pi.Columns[0], OR
            // (b) prefix-filtered `WHERE c_0 = v_0 [AND ...]` with targetCol at pi.Columns[k] (where all c_0..c_{k-1} are in eqLiterals and total predicates == k).
            int targetIdxPos = -1;
            for (int c = 0; c < pi.Columns.Count; c++)
            {
                if (pi.Columns[c].PhysicalNumber == targetCol.PhysicalNumber)
                {
                    targetIdxPos = c;
                    break;
                }
                if (!eqLiterals.ContainsKey(pi.Columns[c].PhysicalNumber))
                {
                    break;
                }
            }
            if (targetIdxPos < 0 || scan.PushedPredicates.Length != targetIdxPos)
            {
                continue;
            }
            // Ensure full index is lossless (matching IndexOnlyExtremaOp.Open / TryExecuteSingleTableExtrema, Gate 4 M-1)
            // and never IgnoreNulls when a prefix filter is present!
            if (targetIdxPos > 0 && pi.IgnoreNulls(idxRules))
            {
                continue;
            }
            if (!CatalogStatisticsProvider.IsLosslessCoveringIndex(table, pi))
            {
                continue;
            }
            // Verify every prefix literal is actually encodable into its index column's key codec!
            bool allPrefixEncodable = true;
            for (int c = 0; c < targetIdxPos; c++)
            {
                IndexColumn ic = pi.Columns[c];
                ColumnDescriptor? pc = CatalogStatisticsProvider.FindColumnByPhysicalNumber(table, ic.PhysicalNumber);
                if (pc is null
                    || IndexKeys.CodecFor(pc, out KeyCodecRefusal refu, ic.Ascending) is not { } codec
                    || refu != KeyCodecRefusal.None
                    || !MultiIndexSeekOp.TryEncodeLiteralKey(eqLiterals[ic.PhysicalNumber], pc, codec, ic.Ascending, testKeyBuf, out _))
                {
                    allPrefixEncodable = false;
                    break;
                }
            }
            if (!allPrefixEncodable)
            {
                continue;
            }

            // Direction: MIN on ASC = forward First non-null; MAX on ASC = reverse Last non-null (flipped for DESC!).
            bool colAsc = pi.Columns[targetIdxPos].Ascending;
            bool reverse = isMin ? !colAsc : colAsc;
            IndexStatistics? st = i < tableStats.Indexes.Length ? tableStats.Indexes[i] : null;
            double height = st?.EstimatedBTreeHeight ?? 2.0;

            var counts = new EstimatedOperationCounts(
                NativePageReads: height,
                BytesDecodedOrCopied: 16,
                ScalarVisits: 1,
                ComparisonOrHashProbes: height * 8.0,
                TempIoBytes: 0,
                AllocationRetentionBytes: 32,
                SynchronizationCrossings: 0,
                PlanConstructionUnits: 0.3);
            SqlCostBreakdown cost = _costModel.Estimate(counts, unitCosts);

            IndexExtremaKind exKind = isMin ? IndexExtremaKind.Min : IndexExtremaKind.Max;
            decisions.Add(new RewriteDecision(
                RewriteRuleId.FieldParameterComparisonToIndexRange,
                operatorId,
                Admitted: true,
                RewriteIneligibilityReason.None,
                $"Selected IndexOnlyExtrema({exKind}({targetCol.Name})) via idx#{pi.Number} (1 B-tree descent, 0 data pages)."));
            return new AccessPathCandidate(
                Kind: PhysicalOperatorKind.IndexOnlyExtrema,
                Index: pi,
                IndexStats: st,
                ReverseTraversal: reverse,
                EstimatedRows: 1.0,
                Counts: counts,
                Cost: cost,
                DeliveredOrder: PhysicalOrderProperty.Unordered,
                Detail: $"index-only {exKind}({targetCol.Name}) via idx#{pi.Number}{(targetIdxPos > 0 ? $" prefix={targetIdxPos}" : "")}",
                MatchedPrefixColumns: targetIdxPos,
                ExtremaKind: exKind,
                ExtremaColumnPhysicalNumber: targetCol.PhysicalNumber);
        }

        return null;
    }

    private PhysicalPlanNode LowerNode(
        LogicalNode logical,
        BoundSelect bound,
        CalibratedUnitCosts unitCosts,
        ref int nextOpId,
        List<RewriteDecision> decisions)
    {
        // Special pattern 1: Top(Sort(child)) -> TopNHeapOp (or SortElimination + Top) when non-PERCENT & PureTotal!
        if (logical is LogicalTop top && top.Child is LogicalSort sort)
        {
            int sortOpId = nextOpId++;
            int topOpId = nextOpId++;

            // First try lowering sort.Child with desiredOrder = sort.Contract.Order so access path can satisfy ORDER BY directly!
            PhysicalPlanNode childNode = LowerNodeWithDesiredOrder(sort.Child, bound, sort.Contract.Order, unitCosts, ref nextOpId, decisions);

            // Check SortElimination (Figure F-116 Rule 2): only when child satisfies ORDER BY and no fallible/effectful TOP hazard (PAR-ERROR)!
            bool sortCanEliminate = childNode.DeliveredOrder.Satisfies(sort.Contract.Order)
                && sort.Contract.Effect == EffectClass.PureTotal
                && !top.Percent;
            if (sortCanEliminate)
            {
                decisions.Add(new RewriteDecision(
                    RewriteRuleId.NativeTraversalToOrderBySatisfaction,
                    sortOpId,
                    Admitted: true,
                    RewriteIneligibilityReason.None,
                    $"Eliminated trailing Sort: child delivers {childNode.DeliveredOrder.Describe()} satisfying {sort.Contract.Order.Describe()}."));

                var topCounts = new EstimatedOperationCounts(0, 0, Math.Min(childNode.EstimatedRows, Math.Max(1.0, top.Count)), 0, 0, 64, 0, 0.2);
                SqlCostBreakdown topCost = _costModel.Estimate(topCounts, unitCosts);
                return new PhysicalPlanNode(
                    OperatorId: topOpId,
                    Kind: PhysicalOperatorKind.TopNHeap,
                    SegmentId: $"top-stream:{topOpId}",
                    SourceName: childNode.SourceName,
                    Detail: $"TOP {top.Count}{(top.WithTies ? " WITH TIES" : "")} (sort eliminated)",
                    Contract: top.Contract,
                    DeliveredOrder: childNode.DeliveredOrder,
                    EstimatedRows: Math.Min(childNode.EstimatedRows, Math.Max(1.0, top.Count)),
                    EstimatedCounts: topCounts,
                    Cost: AddCosts(childNode.Cost, topCost),
                    Children: [childNode],
                    SortEliminated: true,
                    TopCount: (int)Math.Min(int.MaxValue, Math.Ceiling(top.Count)),
                    TopPercent: top.Percent,
                    TopWithTies: top.WithTies);
            }

            // Otherwise, for non-PERCENT TOP k > 0, prefer O(N log k) tie-preserving TopNHeapOp over full O(N log N) Sort!
            if (!top.Percent && top.Count > 0)
            {
                int k = (int)Math.Min(int.MaxValue, Math.Ceiling(top.Count));
                double n = Math.Max(1.0, childNode.EstimatedRows);
                double logK = Math.Log2(Math.Max(2.0, k));
                var heapCounts = new EstimatedOperationCounts(
                    NativePageReads: 0,
                    BytesDecodedOrCopied: n * 32.0,
                    ScalarVisits: n,
                    ComparisonOrHashProbes: n * logK,
                    TempIoBytes: 0,
                    AllocationRetentionBytes: Math.Min(n, k) * 64.0,
                    SynchronizationCrossings: 0,
                    PlanConstructionUnits: 0.5);
                SqlCostBreakdown heapCost = _costModel.Estimate(heapCounts, unitCosts);
                return new PhysicalPlanNode(
                    OperatorId: topOpId,
                    Kind: PhysicalOperatorKind.TopNHeap,
                    SegmentId: $"topn-heap:{topOpId}",
                    SourceName: childNode.SourceName,
                    Detail: $"TopNHeap(k={k}{(top.WithTies ? ", WITH TIES" : "")}, O(N log k))",
                    Contract: top.Contract,
                    DeliveredOrder: PhysicalOrderProperty.FromKeys(sort.Keys),
                    EstimatedRows: Math.Min(n, k),
                    EstimatedCounts: heapCounts,
                    Cost: AddCosts(childNode.Cost, heapCost),
                    Children: [childNode],
                    TopCount: k,
                    TopPercent: false,
                    TopWithTies: top.WithTies);
            }

            // Fallback: full Sort + Top (e.g. TOP PERCENT)
            PhysicalPlanNode sortNode = BuildExplicitSortNode(sortOpId, sort, childNode, unitCosts);
            var pctCounts = new EstimatedOperationCounts(0, 0, childNode.EstimatedRows, 0, 0, 64, 0, 0.2);
            return new PhysicalPlanNode(
                OperatorId: topOpId,
                Kind: PhysicalOperatorKind.TopNHeap,
                SegmentId: $"top-percent:{topOpId}",
                SourceName: sortNode.SourceName,
                Detail: $"TOP {top.Count} PERCENT{(top.WithTies ? " WITH TIES" : "")}",
                Contract: top.Contract,
                DeliveredOrder: sortNode.DeliveredOrder,
                EstimatedRows: Math.Max(1.0, childNode.EstimatedRows * (top.Count / 100.0)),
                EstimatedCounts: pctCounts,
                Cost: AddCosts(sortNode.Cost, _costModel.Estimate(pctCounts, unitCosts)),
                Children: [sortNode],
                TopCount: (int)Math.Ceiling(top.Count),
                TopPercent: true,
                TopWithTies: top.WithTies);
        }

        // Special pattern 2: Single-table ungrouped Aggregate directly over Scan -> check IndexOnlyExtremaOp!
        if (logical is LogicalAggregate agg && agg.Child is LogicalScan aggScan)
        {
            int aggOpId = nextOpId++;
            AccessPathCandidate? extrema = TrySelectIndexOnlyExtrema(agg, aggScan, bound, unitCosts, aggOpId, decisions);
            if (extrema is not null)
            {
                return new PhysicalPlanNode(
                    OperatorId: aggOpId,
                    Kind: PhysicalOperatorKind.IndexOnlyExtrema,
                    SegmentId: $"idx-extrema:{aggScan.TableName}#{extrema.Index!.Number}",
                    SourceName: aggScan.TableName,
                    Detail: extrema.Detail,
                    Contract: agg.Contract,
                    DeliveredOrder: PhysicalOrderProperty.Unordered,
                    EstimatedRows: 1.0,
                    EstimatedCounts: extrema.Counts,
                    Cost: extrema.Cost,
                    Children: [],
                    PhysicalIndexNumber: extrema.Index.Number,
                    ReverseIndexTraversal: extrema.ReverseTraversal,
                    ExtremaKind: extrema.ExtremaKind,
                    ExtremaColumnPhysicalNumber: extrema.ExtremaColumnPhysicalNumber,
                    OutputSchema: BuildOutputSchema(bound));
            }
        }

        return LowerNodeWithDesiredOrder(logical, bound, logical.Contract.Order, unitCosts, ref nextOpId, decisions);
    }

    private PhysicalPlanNode LowerNodeWithDesiredOrder(
        LogicalNode logical,
        BoundSelect bound,
        OrderRequirement desiredOrder,
        CalibratedUnitCosts unitCosts,
        ref int nextOpId,
        List<RewriteDecision> decisions)
    {
        switch (logical)
        {
            case LogicalScan scan:
                return LowerScanNode(scan, bound, desiredOrder, unitCosts, ref nextOpId, decisions, default);

            case LogicalSort sort:
                {
                    int sortOpId = nextOpId++;
                    PhysicalPlanNode child = LowerNodeWithDesiredOrder(sort.Child, bound, sort.Contract.Order, unitCosts, ref nextOpId, decisions);
                    if (child.DeliveredOrder.Satisfies(sort.Contract.Order))
                    {
                        decisions.Add(new RewriteDecision(
                            RewriteRuleId.NativeTraversalToOrderBySatisfaction,
                            sortOpId,
                            Admitted: true,
                            RewriteIneligibilityReason.None,
                            $"Eliminated Sort: child delivers {child.DeliveredOrder.Describe()} satisfying {sort.Contract.Order.Describe()}."));
                        return child with { SortEliminated = true };
                    }
                    decisions.Add(new RewriteDecision(
                        RewriteRuleId.NativeTraversalToOrderBySatisfaction,
                        sortOpId,
                        Admitted: false,
                        RewriteIneligibilityReason.IncompatibleOrdering,
                        $"Retained explicit Sort: child delivers {child.DeliveredOrder.Describe()}, required {sort.Contract.Order.Describe()}."));
                    return BuildExplicitSortNode(sortOpId, sort, child, unitCosts);
                }

            case LogicalProject proj:
                {
                    // Push desiredOrder through pure projection so underlying scan can satisfy ORDER BY / SortElimination!
                    PhysicalPlanNode child = LowerNodeWithDesiredOrder(proj.Child, bound, desiredOrder, unitCosts, ref nextOpId, decisions);
                    int opId = nextOpId++;
                    var counts = new EstimatedOperationCounts(0, 0, child.EstimatedRows * Math.Max(1, proj.Projections.Length), 0, 0, 0, 0, 0.1);
                    return new PhysicalPlanNode(
                        OperatorId: opId,
                        Kind: PhysicalOperatorKind.Project,
                        SegmentId: $"project:{opId}",
                        SourceName: child.SourceName,
                        Detail: $"{proj.Projections.Length} cols",
                        Contract: proj.Contract,
                        DeliveredOrder: child.DeliveredOrder,
                        EstimatedRows: child.EstimatedRows,
                        EstimatedCounts: counts,
                        Cost: AddCosts(child.Cost, _costModel.Estimate(counts, unitCosts)),
                        Children: [child],
                        SortEliminated: child.SortEliminated,
                        OutputSchema: BuildOutputSchema(bound),
                        ProjectionPrograms: BuildProjectionPrograms(bound),
                        SourceSlot: child.SourceSlot,
                        OutputSlots: child.OutputSlots);
                }

            case LogicalFilter filter:
                {
                    PhysicalPlanNode child;
                    IReadOnlyList<LogicalPredicate> residualForSelectivity = filter.Predicates;
                    if (!filter.IsHaving && !filter.IsHavingPreFilter && filter.Child is LogicalScan directScan && !filter.Predicates.IsDefaultOrEmpty)
                    {
                        ImmutableArray<LogicalPredicate> leadingSargable = ExtractLeadingSargableScanPredicates(
                            filter.Predicates, directScan.SourceSlot, directScan.Table, bound, out bool[] absorbedMask);
                        if (leadingSargable.Length > 0)
                        {
                            child = LowerScanNode(directScan, bound, desiredOrder, unitCosts, ref nextOpId, decisions, leadingSargable);
                            if (leadingSargable.Length == filter.Predicates.Length)
                            {
                                residualForSelectivity = [];
                            }
                            else
                            {
                                var residual = new List<LogicalPredicate>(filter.Predicates.Length - leadingSargable.Length);
                                for (int i = 0; i < filter.Predicates.Length; i++)
                                {
                                    if (!absorbedMask[i])
                                    {
                                        residual.Add(filter.Predicates[i]);
                                    }
                                }
                                residualForSelectivity = residual;
                            }
                        }
                        else
                        {
                            child = LowerNodeWithDesiredOrder(filter.Child, bound, desiredOrder, unitCosts, ref nextOpId, decisions);
                        }
                    }
                    else
                    {
                        child = LowerNodeWithDesiredOrder(filter.Child, bound, desiredOrder, unitCosts, ref nextOpId, decisions);
                    }

                    int opId = nextOpId++;
                    double sel = residualForSelectivity.Count == 0
                        ? 1.0
                        : _stats.EstimatePredicatesSelectivity(residualForSelectivity, bound.Sources);
                    double outRows = child.EstimatedRows * sel;
                    var counts = new EstimatedOperationCounts(0, 0, child.EstimatedRows * Math.Max(1, filter.Predicates.Length), child.EstimatedRows, 0, 0, 0, 0.15);
                    bool filterIsSingleSlotLeaf = false;
                    bool filterCoversAll = false;
                    ExpressionProgram? filterProgram;
                    if (filter.IsHaving)
                    {
                        filterProgram = bound.Having;
                    }
                    else if (filter.IsHavingPreFilter)
                    {
                        filterProgram = bound.HavingPreFilter;
                    }
                    else if (bound.Sources.Count == 1)
                    {
                        filterProgram = bound.Where;
                    }
                    else if (filter.OutputSlots.Count == 1)
                    {
                        filterProgram = TryCompileSingleSlotPredicates(filter.Predicates, filter.OutputSlots.First(), bound, out filterCoversAll);
                        filterIsSingleSlotLeaf = filterProgram is not null;
                    }
                    else
                    {
                        filterProgram = bound.Where;
                    }
                    return new PhysicalPlanNode(
                        OperatorId: opId,
                        Kind: PhysicalOperatorKind.Filter,
                        SegmentId: $"filter:{opId}",
                        SourceName: child.SourceName,
                        Detail: filter.FormatHeader(),
                        Contract: filter.Contract,
                        DeliveredOrder: child.DeliveredOrder,
                        EstimatedRows: outRows,
                        EstimatedCounts: counts,
                        Cost: AddCosts(child.Cost, _costModel.Estimate(counts, unitCosts)),
                        Children: [child],
                        PredicateProgram: filterProgram,
                        HasSingleSlotLeafPredicate: filterIsSingleSlotLeaf,
                        PredicateCoversAllNodePredicates: filterCoversAll,
                        SourceSlot: child.SourceSlot,
                        OutputSlots: child.OutputSlots);
                }

            case LogicalAggregate agg:
                {
                    // Re-check IndexOnlyExtrema if agg.Child is a Scan (in case reached via LowerNodeWithDesiredOrder)
                    int opId = nextOpId++;
                    if (agg.Child is LogicalScan aggScan)
                    {
                        AccessPathCandidate? extrema = TrySelectIndexOnlyExtrema(agg, aggScan, bound, unitCosts, opId, decisions);
                        if (extrema is not null)
                        {
                            return new PhysicalPlanNode(
                                OperatorId: opId,
                                Kind: PhysicalOperatorKind.IndexOnlyExtrema,
                                SegmentId: $"idx-extrema:{aggScan.TableName}#{extrema.Index!.Number}",
                                SourceName: aggScan.TableName,
                                Detail: extrema.Detail,
                                Contract: agg.Contract,
                                DeliveredOrder: PhysicalOrderProperty.Unordered,
                                EstimatedRows: 1.0,
                                EstimatedCounts: extrema.Counts,
                                Cost: extrema.Cost,
                                Children: [],
                                PhysicalIndexNumber: extrema.Index.Number,
                                ReverseIndexTraversal: extrema.ReverseTraversal,
                                ExtremaKind: extrema.ExtremaKind,
                                ExtremaColumnPhysicalNumber: extrema.ExtremaColumnPhysicalNumber,
                                OutputSchema: BuildOutputSchema(bound));
                        }
                    }
                    OrderRequirement? groupDesiredOrder = TryBuildStreamingGroupOrder(agg, bound);
                    PhysicalPlanNode child = groupDesiredOrder is not null
                        ? LowerNodeWithDesiredOrder(agg.Child, bound, groupDesiredOrder, unitCosts, ref nextOpId, decisions)
                        : LowerNode(agg.Child, bound, unitCosts, ref nextOpId, decisions);
                    bool isStreamAggregate = groupDesiredOrder is not null
                        && IsStreamAggregateChildOrderCompatible(child, groupDesiredOrder, bound);
                    double outRows = agg.HasExplicitGroupBy
                        ? _stats.EstimateGroupByCardinality(child.EstimatedRows, bound.Keys, bound.Sources)
                        : 1.0;
                    double allocBytes = isStreamAggregate ? 128.0 : outRows * 64.0;
                    var counts = new EstimatedOperationCounts(0, 0, child.EstimatedRows, child.EstimatedRows, 0, allocBytes, 0, 0.3);
                    return new PhysicalPlanNode(
                        OperatorId: opId,
                        Kind: PhysicalOperatorKind.Aggregate,
                        SegmentId: isStreamAggregate ? $"stream-aggregate:{opId}" : $"aggregate:{opId}",
                        SourceName: child.SourceName,
                        Detail: isStreamAggregate ? $"Stream{agg.FormatHeader()}" : agg.FormatHeader(),
                        Contract: agg.Contract,
                        DeliveredOrder: isStreamAggregate
                            ? PhysicalOrderProperty.FromKeys(groupDesiredOrder!.OrderKeys)
                            : PhysicalOrderProperty.Unordered,
                        EstimatedRows: outRows,
                        EstimatedCounts: counts,
                        Cost: AddCosts(child.Cost, _costModel.Estimate(counts, unitCosts)),
                        Children: [child],
                        SourceSlot: child.SourceSlot,
                        OutputSlots: child.OutputSlots);
                }

            case LogicalDistinct dist:
                {
                    OrderRequirement? distinctDesiredOrder = TryBuildStreamingDistinctOrder(dist, bound);
                    PhysicalPlanNode child = distinctDesiredOrder is not null
                        ? LowerNodeWithDesiredOrder(dist.Child, bound, distinctDesiredOrder, unitCosts, ref nextOpId, decisions)
                        : LowerNode(dist.Child, bound, unitCosts, ref nextOpId, decisions);
                    bool isStreamDistinct = distinctDesiredOrder is not null && child.DeliveredOrder.Satisfies(distinctDesiredOrder);
                    int opId = nextOpId++;
                    double outRows = Math.Max(1.0, child.EstimatedRows * 0.5);
                    double allocBytes = isStreamDistinct ? 64.0 : outRows * 48.0;
                    var counts = new EstimatedOperationCounts(0, 0, child.EstimatedRows, child.EstimatedRows, 0, allocBytes, 0, 0.25);
                    return new PhysicalPlanNode(
                        OperatorId: opId,
                        Kind: PhysicalOperatorKind.Distinct,
                        SegmentId: isStreamDistinct ? $"stream-distinct:{opId}" : $"distinct:{opId}",
                        SourceName: child.SourceName,
                        Detail: dist.IsDistinctRow ? "DISTINCTROW" : (isStreamDistinct ? "STREAM DISTINCT" : "DISTINCT"),
                        Contract: dist.Contract,
                        DeliveredOrder: isStreamDistinct
                            ? PhysicalOrderProperty.FromKeys(distinctDesiredOrder!.OrderKeys)
                            : PhysicalOrderProperty.Unordered,
                        EstimatedRows: outRows,
                        EstimatedCounts: counts,
                        Cost: AddCosts(child.Cost, _costModel.Estimate(counts, unitCosts)),
                        Children: [child],
                        SourceSlot: child.SourceSlot,
                        OutputSlots: child.OutputSlots);
                }

            case LogicalTop top:
                {
                    PhysicalPlanNode child = LowerNode(top.Child, bound, unitCosts, ref nextOpId, decisions);
                    int opId = nextOpId++;
                    double outRows = top.Percent ? child.EstimatedRows * (top.Count / 100.0) : Math.Min(child.EstimatedRows, top.Count);
                    var counts = new EstimatedOperationCounts(0, 0, Math.Max(1.0, outRows), 0, 0, 32, 0, 0.15);
                    return new PhysicalPlanNode(
                        OperatorId: opId,
                        Kind: PhysicalOperatorKind.TopNHeap,
                        SegmentId: $"top:{opId}",
                        SourceName: child.SourceName,
                        Detail: top.FormatHeader(),
                        Contract: top.Contract,
                        DeliveredOrder: child.DeliveredOrder,
                        EstimatedRows: outRows,
                        EstimatedCounts: counts,
                        Cost: AddCosts(child.Cost, _costModel.Estimate(counts, unitCosts)),
                        Children: [child],
                        TopCount: (int)Math.Ceiling(top.Count),
                        TopPercent: top.Percent,
                        TopWithTies: top.WithTies,
                        SourceSlot: child.SourceSlot,
                        OutputSlots: child.OutputSlots);
                }

            case LogicalJoin join:
                {
                    var dpccp = new DpccpJoinEnumerator(this);
                    return dpccp.LowerJoin(join, bound, unitCosts, ref nextOpId, decisions);
                }

            case LogicalValues vals:
                {
                    int opId = nextOpId++;
                    var counts = new EstimatedOperationCounts(0, 0, vals.RowCount, 0, 0, 0, 0, 0.05);
                    return new PhysicalPlanNode(
                        OperatorId: opId,
                        Kind: PhysicalOperatorKind.Values,
                        SegmentId: $"values:{opId}",
                        SourceName: "<values>",
                        Detail: $"rows={vals.RowCount}",
                        Contract: vals.Contract,
                        DeliveredOrder: PhysicalOrderProperty.Unordered,
                        EstimatedRows: vals.RowCount,
                        EstimatedCounts: counts,
                        Cost: _costModel.Estimate(counts, unitCosts),
                        Children: []);
                }

            case LogicalDerivedScope derived:
                {
                    PhysicalPlanNode inner = LowerNode(derived.Child, derived.InnerBoundSelect, unitCosts, ref nextOpId, decisions);
                    int opId = nextOpId++;
                    return new PhysicalPlanNode(
                        OperatorId: opId,
                        Kind: PhysicalOperatorKind.DerivedScope,
                        SegmentId: $"derived:{opId}",
                        SourceName: derived.ScopeName,
                        Detail: derived.FormatHeader(),
                        Contract: derived.Contract,
                        DeliveredOrder: RemapDerivedDeliveredOrder(inner.DeliveredOrder, derived),
                        EstimatedRows: inner.EstimatedRows,
                        EstimatedCounts: inner.EstimatedCounts,
                        Cost: inner.Cost,
                        Children: [inner],
                        SourceSlot: derived.SourceSlot,
                        OutputSlots: [derived.SourceSlot]);
                }

            case LogicalSetOp setOp:
                {
                    var arms = ImmutableArray.CreateBuilder<PhysicalPlanNode>(setOp.Arms.Length);
                    double totalRows = 0;
                    SqlCostBreakdown? accCost = null;
                    for (int i = 0; i < setOp.Arms.Length; i++)
                    {
                        BoundSelect armBound = i < setOp.ArmBoundSelects.Length ? setOp.ArmBoundSelects[i] : bound;
                        PhysicalPlanNode armNode = LowerNode(setOp.Arms[i], armBound, unitCosts, ref nextOpId, decisions);
                        arms.Add(armNode);
                        totalRows += armNode.EstimatedRows;
                        accCost = accCost is null ? armNode.Cost : AddCosts(accCost, armNode.Cost);
                    }
                    int opId = nextOpId++;
                    var counts = new EstimatedOperationCounts(0, 0, totalRows, totalRows, 0, 64, 0, 0.3);
                    return new PhysicalPlanNode(
                        OperatorId: opId,
                        Kind: PhysicalOperatorKind.SetOp,
                        SegmentId: $"setop:{opId}",
                        SourceName: "UNION",
                        Detail: setOp.FormatHeader(),
                        Contract: setOp.Contract,
                        DeliveredOrder: PhysicalOrderProperty.Unordered,
                        EstimatedRows: totalRows,
                        EstimatedCounts: counts,
                        Cost: accCost is null ? _costModel.Estimate(counts, unitCosts) : AddCosts(accCost, _costModel.Estimate(counts, unitCosts)),
                        Children: arms.ToImmutable());
                }

            case LogicalCrosstab xt:
                {
                    PhysicalPlanNode child = LowerNode(xt.Child, bound, unitCosts, ref nextOpId, decisions);
                    int opId = nextOpId++;
                    var counts = new EstimatedOperationCounts(0, 0, child.EstimatedRows, child.EstimatedRows, 0, child.EstimatedRows * 64.0, 0, 0.5);
                    return new PhysicalPlanNode(
                        OperatorId: opId,
                        Kind: PhysicalOperatorKind.Crosstab,
                        SegmentId: $"crosstab:{opId}",
                        SourceName: child.SourceName,
                        Detail: xt.FormatHeader(),
                        Contract: xt.Contract,
                        DeliveredOrder: PhysicalOrderProperty.Unordered,
                        EstimatedRows: Math.Max(1.0, Math.Sqrt(Math.Max(1.0, child.EstimatedRows))),
                        EstimatedCounts: counts,
                        Cost: AddCosts(child.Cost, _costModel.Estimate(counts, unitCosts)),
                        Children: [child]);
                }

            case LogicalSubqueryApply apply:
                {
                    PhysicalPlanNode child = LowerNode(apply.Child, bound, unitCosts, ref nextOpId, decisions);
                    PhysicalPlanNode subPlan = LowerNode(apply.SubqueryPlan, apply.SubqueryBoundSelect, unitCosts, ref nextOpId, decisions);
                    int opId = nextOpId++;
                    var counts = new EstimatedOperationCounts(0, 0, child.EstimatedRows, child.EstimatedRows * Math.Max(1.0, subPlan.EstimatedRows), 0, 64, 0, 0.4);
                    return new PhysicalPlanNode(
                        OperatorId: opId,
                        Kind: PhysicalOperatorKind.SubqueryApply,
                        SegmentId: $"subquery-apply:{opId}",
                        SourceName: child.SourceName,
                        Detail: apply.FormatHeader(),
                        Contract: apply.Contract,
                        DeliveredOrder: child.DeliveredOrder,
                        EstimatedRows: child.EstimatedRows,
                        EstimatedCounts: counts,
                        Cost: AddCosts(AddCosts(child.Cost, subPlan.Cost), _costModel.Estimate(counts, unitCosts)),
                        Children: [child, subPlan],
                        SubqueryIndex: apply.SubqueryIndex,
                        SubqueryIsTopLevelWhereConjunct: apply.IsTopLevelWhereConjunct,
                        SubqueryIsNegated: apply.IsNegated);
                }

            default:
                throw new InvalidOperationException($"Unsupported logical node kind: {logical.GetType().Name}");
        }
    }

    private PhysicalPlanNode BuildExplicitSortNode(
        int sortOpId,
        LogicalSort sort,
        PhysicalPlanNode child,
        CalibratedUnitCosts unitCosts)
    {
        double n = Math.Max(1.0, child.EstimatedRows);
        double nLogN = n * Math.Log2(Math.Max(2.0, n));
        var sortCounts = new EstimatedOperationCounts(
            NativePageReads: 0,
            BytesDecodedOrCopied: n * 48.0,
            ScalarVisits: n * Math.Max(1, sort.Keys.Length),
            ComparisonOrHashProbes: nLogN,
            TempIoBytes: 0,
            AllocationRetentionBytes: n * 64.0,
            SynchronizationCrossings: 0,
            PlanConstructionUnits: 0.4);
        SqlCostBreakdown sortCost = _costModel.Estimate(sortCounts, unitCosts);
        return new PhysicalPlanNode(
            OperatorId: sortOpId,
            Kind: PhysicalOperatorKind.Sort,
            SegmentId: $"sort:{sortOpId}",
            SourceName: child.SourceName,
            Detail: sort.FormatHeader(),
            Contract: sort.Contract,
            DeliveredOrder: PhysicalOrderProperty.FromKeys(sort.Keys),
            EstimatedRows: child.EstimatedRows,
            EstimatedCounts: sortCounts,
            Cost: AddCosts(child.Cost, sortCost),
            Children: [child]);
    }

    internal static OrderRequirement? TryBuildStreamingGroupOrder(LogicalAggregate agg, BoundSelect bound)
    {
        if (!agg.HasExplicitGroupBy
            || agg.Contract.Order.HasOrderSensitiveAggregate
            || bound.Keys.Count == 0
            || bound.Tree is not null
            || bound.Sources.Count != 1
            || bound.Sources[0].Subquery is not null
            || bound.ComplexExpansionList.Count > 0)
        {
            return null;
        }
        return TryBuildGroupKeysOrderRequirement(bound, agg.Contract.RepresentativeSpelling);
    }

    internal static OrderRequirement? TryBuildGroupKeysOrderRequirement(
        BoundSelect bound,
        RepresentativeSpellingPolicy spellingPolicy = RepresentativeSpellingPolicy.AnyInputRepresentative)
    {
        if (bound.Keys.Count == 0)
        {
            return null;
        }
        var keys = ImmutableArray.CreateBuilder<OrderKeyRequirement>(bound.Keys.Count);
        for (int i = 0; i < bound.Keys.Count; i++)
        {
            if (bound.KeyMemoPrefix[i] || bound.KeyCoerceToText[i])
            {
                return null;
            }
            if (bound.Keys[i].BareField is not { Source: 0, Column: { } col }
                || col.TypeCode == NativeTypes.Memo
                || col.CalculatedResultType is not null)
            {
                return null;
            }
            if (spellingPolicy == RepresentativeSpellingPolicy.RecordedAceQuicksortRepresentative
                && col.TypeCode == NativeTypes.Text)
            {
                return null;
            }
            keys.Add(new OrderKeyRequirement(
                ExpressionText: col.Name,
                Descending: false,
                MemoPrefix: false,
                IsGuid: col.TypeCode == NativeTypes.Guid,
                OutputColumnIndex: -1,
                SourceSlot: 0,
                ColumnPhysicalNumber: col.PhysicalNumber));
        }
        return OrderRequirement.Explicit(keys.ToImmutable());
    }

    internal static bool HasTextMinMaxAggregate(BoundSelect bound)
    {
        for (int a = 0; a < bound.Aggregates.Count; a++)
        {
            AggregateSpec agg = bound.Aggregates[a];
            if (agg.Kind is AggregateKind.Min or AggregateKind.Max
                && (agg.FieldType is 10 or 12
                    || agg.SourceColumn?.TypeCode is NativeTypes.Text or NativeTypes.Memo
                    || agg.Result is VarType.Bstr or VarType.Empty))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool IsStreamAggregateChildOrderCompatible(
        PhysicalPlanNode childNode,
        OrderRequirement groupReq,
        BoundSelect bound)
    {
        if (!childNode.DeliveredOrder.Satisfies(groupReq))
        {
            return false;
        }
        if (HasTextMinMaxAggregate(bound))
        {
            // r-sql-13b/agg-min-max-text & r-q-expr-sql/eq-repr-order: Min/Max over Text preserves first-seen spelling
            // in storage order on equal-collation ties; reverse traversal or trailing index/sort columns would reorder
            // rows within a group away from RowId ascending order (Gate 4 M-8).
            if (childNode.ReverseIndexTraversal
                || childNode.DeliveredOrder.Reversed
                || childNode.DeliveredOrder.Kind != PhysicalOrderKind.IndexOrder
                || childNode.DeliveredOrder.Keys.Length != bound.Keys.Count)
            {
                return false;
            }
        }
        return true;
    }

    internal static OrderRequirement? TryBuildStreamingDistinctOrder(LogicalDistinct dist, BoundSelect bound)
    {
        if (dist.IsDistinctRow
            || bound.IsRecordedDerivedMemoDistinct
            || bound.Grouped
            || bound.Tree is not null
            || bound.Sources.Count != 1
            || bound.Sources[0].Subquery is not null
            || bound.ComplexExpansionList.Count > 0)
        {
            return null;
        }
        return TryBuildDistinctKeysOrderRequirement(bound, dist.Contract.RepresentativeSpelling);
    }

    internal static OrderRequirement? TryBuildDistinctKeysOrderRequirement(BoundSelect bound, RepresentativeSpellingPolicy spellingPolicy)
    {
        if (bound.ColumnList.Count == 0)
        {
            return null;
        }
        var keys = ImmutableArray.CreateBuilder<OrderKeyRequirement>(bound.ColumnList.Count);
        for (int i = 0; i < bound.ColumnList.Count; i++)
        {
            ResultColumn rc = bound.ColumnList[i];
            if (rc.Origin != ColumnOrigin.BaseColumn
                || rc.Program.BareField is not { Source: 0, Column: { } col }
                || col.TypeCode == NativeTypes.Memo
                || col.CalculatedResultType is not null)
            {
                return null;
            }
            if (spellingPolicy == RepresentativeSpellingPolicy.RecordedAceQuicksortRepresentative
                && col.TypeCode == NativeTypes.Text)
            {
                return null;
            }
            keys.Add(new OrderKeyRequirement(
                ExpressionText: col.Name,
                Descending: false,
                MemoPrefix: false,
                IsGuid: col.TypeCode == NativeTypes.Guid,
                OutputColumnIndex: i,
                SourceSlot: 0,
                ColumnPhysicalNumber: col.PhysicalNumber));
        }
        return OrderRequirement.Explicit(keys.ToImmutable());
    }

    private AccessPathCandidate SelectLowestCostCandidate(
        List<AccessPathCandidate> candidates,
        OrderRequirement desiredOrder,
        CalibratedUnitCosts unitCosts)
    {
        bool requireStorage = desiredOrder.Kind == OrderRequirementKind.ExactStorageOrder
            || desiredOrder.HasOrderSensitiveAggregate;
        bool requireExactIndex = desiredOrder.Kind == OrderRequirementKind.ExactIndexOrder;
        bool anySatisfiesExactIndex = false;
        if (requireExactIndex)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].DeliveredOrder.Satisfies(desiredOrder))
                {
                    anySatisfiesExactIndex = true;
                    break;
                }
            }
        }

        AccessPathCandidate? best = null;
        double bestEffectiveCost = double.PositiveInfinity;

        for (int i = 0; i < candidates.Count; i++)
        {
            AccessPathCandidate c = candidates[i];
            // Gate 4 B-3: enforce ExactStorageOrder / HasOrderSensitiveAggregate (First/Last/Sum(Double) F-115)!
            if (requireStorage && !c.DeliveredOrder.Satisfies(desiredOrder))
            {
                continue;
            }
            // Gate 4 M-4: enforce ExactIndexOrder (r-q105 Dynaset PK order); only fall back to TableScan when no index candidate satisfies it.
            if (requireExactIndex)
            {
                if (anySatisfiesExactIndex && !c.DeliveredOrder.Satisfies(desiredOrder))
                {
                    continue;
                }
                if (!anySatisfiesExactIndex && c.Kind != PhysicalOperatorKind.TableScan)
                {
                    continue;
                }
            }

            double effectiveCost = c.Cost.TotalNetCost;
            // If ExplicitOrderBy is desired and this candidate does NOT satisfy it, add expected downstream Sort cost
            // so an ordered index scan or covering ordered scan can beat an unordered table scan + sort!
            if (desiredOrder.Kind == OrderRequirementKind.ExplicitOrderBy && !c.DeliveredOrder.Satisfies(desiredOrder))
            {
                double n = Math.Max(1.0, c.EstimatedRows);
                var sortCounts = new EstimatedOperationCounts(0, n * 48.0, n, n * Math.Log2(Math.Max(2.0, n)), 0, n * 64.0, 0, 0.4);
                effectiveCost += _costModel.Estimate(sortCounts, unitCosts).TotalNetCost;
            }

            if (best is null || effectiveCost < bestEffectiveCost)
            {
                best = c;
                bestEffectiveCost = effectiveCost;
            }
        }

        return best ?? candidates[0];
    }

    private static bool ContainsIsNull(SyntaxNode? node)
    {
        if (node is null) return false;
        if (node.Kind == SyntaxKind.IsNull) return true;
        if (ContainsIsNull(node.Left) || ContainsIsNull(node.Right)) return true;
        if (node.Items.Count > 0)
        {
            for (int i = 0; i < node.Items.Count; i++)
            {
                if (ContainsIsNull(node.Items[i])) return true;
            }
        }
        return false;
    }

    private PhysicalPlanNode LowerScanNode(
        LogicalScan scan,
        BoundSelect bound,
        OrderRequirement desiredOrder,
        CalibratedUnitCosts unitCosts,
        ref int nextOpId,
        List<RewriteDecision> decisions,
        ImmutableArray<LogicalPredicate> extraFilterPredicates)
    {
        int opId = nextOpId++;
        AccessPathSelectionResult sel = SelectScanPath(scan, bound, desiredOrder, unitCosts, opId, extraFilterPredicates);
        decisions.AddRange(sel.Decisions);
        AccessPathCandidate w = sel.Selected;
        string segId = w.Index is not null
            ? $"{w.Kind.ToString().ToLowerInvariant()}:{scan.TableName}#{w.Index.Number}"
            : $"table-scan:{scan.TableName}";
        ExpressionProgram? scanPredicate = null;
        bool scanIsSingleSlotLeaf = false;
        bool scanCoversAll = false;
        if (bound.Sources.Count == 1)
        {
            if (!scan.PushedPredicates.IsDefaultOrEmpty && bound.Where is not null)
            {
                scanPredicate = bound.Where;
            }
        }
        else
        {
            ImmutableArray<LogicalPredicate> leafPreds = extraFilterPredicates.IsDefaultOrEmpty
                ? scan.PushedPredicates
                : scan.PushedPredicates.IsDefaultOrEmpty
                    ? extraFilterPredicates
                    : scan.PushedPredicates.AddRange(extraFilterPredicates);
            if (!leafPreds.IsDefaultOrEmpty)
            {
                scanPredicate = TryCompileSingleSlotPredicates(leafPreds, scan.SourceSlot, bound, out scanCoversAll);
                scanIsSingleSlotLeaf = scanPredicate is not null;
            }
        }
        ImmutableArray<ComplexValueExpansion> complexExpansions = bound.Sources.Count == 1 && bound.ComplexExpansionList.Count > 0
            ? [.. bound.ComplexExpansionList]
            : default;
        return new PhysicalPlanNode(
            OperatorId: opId,
            Kind: w.Kind,
            SegmentId: segId,
            SourceName: scan.TableName,
            Detail: w.Detail,
            Contract: scan.Contract,
            DeliveredOrder: w.DeliveredOrder,
            EstimatedRows: w.EstimatedRows,
            EstimatedCounts: w.Counts,
            Cost: w.Cost,
            Children: [],
            PhysicalIndexNumber: w.Index?.Number,
            ReverseIndexTraversal: w.ReverseTraversal,
            SeekBounds: w.SeekBounds,
            PredicateProgram: scanPredicate,
            HasSingleSlotLeafPredicate: scanIsSingleSlotLeaf,
            PredicateCoversAllNodePredicates: scanCoversAll,
            ComplexExpansions: complexExpansions,
            SourceSlot: scan.SourceSlot,
            OutputSlots: [scan.SourceSlot]);
    }

    internal static TupleSchema BuildOutputSchema(BoundSelect bound)
    {
        if (bound.ColumnList.Count == 0)
        {
            return TupleSchema.Empty;
        }
        var cols = ImmutableArray.CreateBuilder<TupleColumnDescriptor>(bound.ColumnList.Count);
        for (int i = 0; i < bound.ColumnList.Count; i++)
        {
            ResultColumn rc = bound.ColumnList[i];
            int ft = rc.FieldType ?? 0;
            ColumnSemanticFlags fixedFlags = ColumnSemanticFlags.None;
            int srcSlot = -1;
            int physNum = -1;
            if (rc.SourceColumn is { } sc)
            {
                srcSlot = sc.SourceIndex;
                physNum = sc.Column.PhysicalNumber;
                if (rc.Origin == ColumnOrigin.BaseColumn)
                {
                    fixedFlags |= ColumnSemanticFlags.StoredField | ProjectOp.FlagsForColumn(sc.Column);
                }
            }
            if (ft == 15)
            {
                fixedFlags |= ColumnSemanticFlags.Guid;
            }
            else if (ft == 26)
            {
                fixedFlags |= ColumnSemanticFlags.ExtendedDateTime;
            }
            else if (ft == 1)
            {
                fixedFlags |= ColumnSemanticFlags.Boolean;
            }
            VarType declared = MapFieldTypeToVarType(ft);
            cols.Add(new TupleColumnDescriptor(
                Name: rc.Name,
                DeclaredType: declared,
                FieldType: ft,
                FixedFlags: fixedFlags,
                HasDynamicFlags: rc.Origin == ColumnOrigin.Expression || ft is 0 or 15 or 26,
                SourceSlot: srcSlot,
                PhysicalColumnNumber: physNum));
        }
        return new TupleSchema(cols.MoveToImmutable());
    }

    internal static ImmutableArray<ExpressionProgram> BuildProjectionPrograms(BoundSelect bound)
    {
        if (bound.ColumnList.Count == 0)
        {
            return ImmutableArray<ExpressionProgram>.Empty;
        }
        var progs = ImmutableArray.CreateBuilder<ExpressionProgram>(bound.ColumnList.Count);
        for (int i = 0; i < bound.ColumnList.Count; i++)
        {
            progs.Add(bound.ColumnList[i].Program);
        }
        return progs.MoveToImmutable();
    }

    private static VarType MapFieldTypeToVarType(int daoFieldType) => daoFieldType switch
    {
        1 => VarType.Bool,
        2 => VarType.UI1,
        3 => VarType.I2,
        4 => VarType.I4,
        5 => VarType.Currency,
        6 => VarType.R4,
        7 => VarType.R8,
        8 => VarType.Date,
        9 or 11 => VarType.Array | VarType.UI1,
        10 or 12 or 15 or 26 => VarType.Bstr,
        16 or 19 => VarType.I8,
        20 => VarType.Decimal,
        _ => VarType.Empty,
    };

    /// <summary>
    /// Gate 4 M-1: Remaps a derived table's inner delivered order into the outer <see cref="LogicalDerivedScope.SourceSlot"/>
    /// namespace ONLY for keys that provably correspond to an identity-projected output column of
    /// <see cref="LogicalDerivedScope.InnerBoundSelect"/> (never non-identity expressions like <c>-Id</c> or <c>Id Mod 5</c>).
    /// </summary>
    private static PhysicalOrderProperty RemapDerivedDeliveredOrder(
        PhysicalOrderProperty innerOrder,
        LogicalDerivedScope derived)
    {
        if (innerOrder.Kind is not (PhysicalOrderKind.IndexOrder or PhysicalOrderKind.ExplicitKeys)
            || innerOrder.Keys.IsDefaultOrEmpty)
        {
            return PhysicalOrderProperty.Unordered;
        }

        BoundSelect innerBound = derived.InnerBoundSelect;
        var remapped = ImmutableArray.CreateBuilder<OrderKeyRequirement>(innerOrder.Keys.Length);

        for (int i = 0; i < innerOrder.Keys.Length; i++)
        {
            OrderKeyRequirement ik = innerOrder.Keys[i];
            int matchedDerivedIdx = -1;
            ResultColumn? matchedCol = null;

            for (int dIdx = 0; dIdx < innerBound.ColumnList.Count; dIdx++)
            {
                ResultColumn rc = innerBound.ColumnList[dIdx];
                // Case A: direct identity projection of a base column or bare GROUP BY key (never an expression like `-Id` or `Id Mod 5`).
                if (rc.Origin is ColumnOrigin.BaseColumn or ColumnOrigin.GroupKey
                    && !rc.IsGroupExpressionKey
                    && rc.SourceColumn is { } sc
                    && rc.Program.BareField is { } bf
                    && bf.Source == sc.SourceIndex
                    && bf.Column.PhysicalNumber == sc.Column.PhysicalNumber
                    && ik.SourceSlot == sc.SourceIndex
                    && ik.ColumnPhysicalNumber == sc.Column.PhysicalNumber)
                {
                    matchedDerivedIdx = dIdx;
                    matchedCol = rc;
                    break;
                }

                // Case B: identity pass-through of a nested derived column whose order was already remapped to (innerSlot, -1, innerDerivedIdx).
                if (rc.Origin == ColumnOrigin.DerivedColumn
                    && ik.SourceSlot >= 0
                    && ik.ColumnPhysicalNumber < 0
                    && ik.OutputColumnIndex >= 0
                    && rc.Root is { Kind: SyntaxKind.Name, IsParameterMarker: false, Text: { Length: > 0 } refName }
                    && NullSafety.TryResolveColumn(refName, innerBound.Sources, out int innerSlot, out _, out int innerDerivedIdx)
                    && innerSlot == ik.SourceSlot
                    && innerDerivedIdx == ik.OutputColumnIndex)
                {
                    matchedDerivedIdx = dIdx;
                    matchedCol = rc;
                    break;
                }
            }

            if (matchedDerivedIdx < 0 || matchedCol is null)
            {
                break; // Prefix order stops at the first non-identity-projected key.
            }

            remapped.Add(new OrderKeyRequirement(
                ExpressionText: matchedCol.Name,
                Descending: ik.Descending,
                MemoPrefix: ik.MemoPrefix,
                IsGuid: ik.IsGuid,
                OutputColumnIndex: matchedDerivedIdx,
                SourceSlot: derived.SourceSlot,
                ColumnPhysicalNumber: -1));
        }

        return remapped.Count > 0
            ? PhysicalOrderProperty.FromKeys(remapped.ToImmutable())
            : PhysicalOrderProperty.Unordered;
    }

    private static ImmutableArray<LogicalPredicate> ExtractLeadingSargableScanPredicates(
        ImmutableArray<LogicalPredicate> filterPredicates,
        int sourceSlot,
        TableDefinition table,
        BoundSelect bound,
        out bool[] absorbedMask)
    {
        absorbedMask = new bool[filterPredicates.Length];
        var builder = ImmutableArray.CreateBuilder<LogicalPredicate>(filterPredicates.Length);

        // Precompute non-IgnoreNulls indexed leading columns so a `!IsPureTotal` predicate on an UNINDEXED column
        // immediately halts hoisting (Gate 4 B-2, preserving r-par-1/err-where-evaluation-order).
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        var indexedLeadingCols = new HashSet<int>();
        for (int i = 0; i < table.PhysicalIndexes.Count; i++)
        {
            PhysicalIndex pi = table.PhysicalIndexes[i];
            if (pi.Columns.Count > 0 && !pi.IgnoreNulls(idxRules))
            {
                indexedLeadingCols.Add(pi.Columns[0].PhysicalNumber);
            }
        }
        if (indexedLeadingCols.Count == 0)
        {
            return ImmutableArray<LogicalPredicate>.Empty;
        }

        var dummyEq = new HashSet<int>();
        var dummyRange = new HashSet<int>();
        var dummyMulti = new Dictionary<int, int>();
        var dummyEqB = new Dictionary<int, List<SargableBoundSpec>>();
        var dummyRangeB = new Dictionary<int, List<SargableBoundSpec>>();
        var dummyMultiB = new Dictionary<int, List<SargableBoundSpec>>();

        // Once any `!IsPureTotal` predicate is encountered, we ONLY allow additional bounds on that SAME already-indexed
        // column (e.g. `Id >= [p1] AND Id <= [p2]`), NEVER hoisting predicates on OTHER columns past a fallible bound!
        bool seenFallibleBound = false;
        var fallibleIndexedCols = new HashSet<int>();

        for (int i = 0; i < filterPredicates.Length; i++)
        {
            LogicalPredicate pred = filterPredicates[i];
            if (pred.ReferencedSlots.Count == 1 && pred.ReferencedSlots.Contains(sourceSlot))
            {
                dummyEq.Clear();
                dummyRange.Clear();
                dummyMulti.Clear();
                dummyEqB.Clear();
                dummyRangeB.Clear();
                dummyMultiB.Clear();
                bool hasNull = false;
                ExtractPredicateColumnConstraints(
                    [pred],
                    sourceSlot,
                    table,
                    bound,
                    dummyEq,
                    dummyRange,
                    dummyMulti,
                    dummyEqB,
                    dummyRangeB,
                    dummyMultiB,
                    ref hasNull);

                int targetColPhys = -1;
                if (dummyEq.Count == 1 && dummyRange.Count == 0 && dummyMulti.Count == 0)
                {
                    targetColPhys = dummyEq.First();
                }
                else if (dummyRange.Count == 1 && dummyEq.Count == 0 && dummyMulti.Count == 0)
                {
                    targetColPhys = dummyRange.First();
                }
                else if (dummyMulti.Count == 1 && dummyEq.Count == 0 && dummyRange.Count == 0)
                {
                    targetColPhys = dummyMulti.Keys.First();
                }

                if (targetColPhys >= 0)
                {
                    bool isIndexed = indexedLeadingCols.Contains(targetColPhys);
                    if (!pred.IsPureTotal)
                    {
                        if (!isIndexed)
                        {
                            // Gate 4 B-2: `!IsPureTotal` predicate on an UNINDEXED column stops hoisting immediately!
                            break;
                        }
                        if (seenFallibleBound && !fallibleIndexedCols.Contains(targetColPhys))
                        {
                            // Gate 4 B-2: do not hoist a predicate on a DIFFERENT column past an earlier `!IsPureTotal` predicate!
                            break;
                        }
                        seenFallibleBound = true;
                        fallibleIndexedCols.Add(targetColPhys);
                        builder.Add(pred);
                        absorbedMask[i] = true;
                        continue;
                    }
                    else
                    {
                        if (seenFallibleBound && !fallibleIndexedCols.Contains(targetColPhys))
                        {
                            // Gate 4 B-2: do not hoist predicates on other columns past an earlier `!IsPureTotal` predicate!
                            break;
                        }
                        builder.Add(pred);
                        absorbedMask[i] = true;
                        continue;
                    }
                }
            }
            if (!pred.IsPureTotal || seenFallibleBound)
            {
                // Preserve r-par-1/err-where-evaluation-order: do not hoist sargable bounds past an earlier
                // non-sargable fallible/volatile/host conjunct (e.g. `1 / CustId > 0 AND Id = [p]`).
                break;
            }
        }
        return builder.ToImmutable();
    }

    private static ImmutableArray<SargableBoundSpec> CollectMatchedSeekBounds(
        PhysicalIndex index,
        int matchedPrefix,
        bool hasTrailingRange,
        Dictionary<int, List<SargableBoundSpec>> eqBoundsByCol,
        Dictionary<int, List<SargableBoundSpec>> rangeBoundsByCol)
    {
        var builder = ImmutableArray.CreateBuilder<SargableBoundSpec>();
        for (int c = 0; c < matchedPrefix && c < index.Columns.Count; c++)
        {
            if (eqBoundsByCol.TryGetValue(index.Columns[c].PhysicalNumber, out List<SargableBoundSpec>? list))
            {
                builder.AddRange(list);
            }
        }
        if (hasTrailingRange && matchedPrefix < index.Columns.Count)
        {
            if (rangeBoundsByCol.TryGetValue(index.Columns[matchedPrefix].PhysicalNumber, out List<SargableBoundSpec>? list))
            {
                builder.AddRange(list);
            }
        }
        return builder.ToImmutable();
    }

    private static void AddBound(Dictionary<int, List<SargableBoundSpec>> map, int colPhys, SargableBoundSpec spec)
    {
        if (!map.TryGetValue(colPhys, out List<SargableBoundSpec>? list))
        {
            list = [];
            map[colPhys] = list;
        }
        list.Add(spec);
    }

    /// <summary>
    /// Gate 4 M-3: Maps every positional <c>?</c> marker <see cref="SyntaxNode"/> across <paramref name="bound"/>'s syntax
    /// (ordered by global source offset <c>fragment.Start + node.Offset</c>) to its exact slot index in
    /// <see cref="BoundSelect.Parameters"/>. Returns <see langword="null"/> whenever there are no <c>?</c> parameters
    /// or if any count ambiguity exists (failing closed on <c>?</c> sargability).
    /// </summary>
    private static Dictionary<SyntaxNode, int>? BuildPositionalParamIndexByNode(BoundSelect bound)
    {
        if (!bound.HasQuestionParameterMarker || bound.Parameters.Count == 0)
        {
            return null;
        }
        var questionParamIndices = new List<int>();
        for (int i = 0; i < bound.Parameters.Count; i++)
        {
            if (bound.Parameters[i].Name == "?")
            {
                questionParamIndices.Add(i);
            }
        }
        if (questionParamIndices.Count == 0)
        {
            return null;
        }

        var markers = new List<(int GlobalOffset, SyntaxNode Node)>(questionParamIndices.Count);
        CollectQuestionMarkers(bound.Syntax, markers);
        markers.Sort(static (a, b) => a.GlobalOffset.CompareTo(b.GlobalOffset));

        if (markers.Count != questionParamIndices.Count)
        {
            return null; // Ambiguous (e.g. `?` inside a nested scope or rewritten span): decline `?` sargability safely.
        }

        var map = new Dictionary<SyntaxNode, int>(markers.Count, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < markers.Count; i++)
        {
            if (!map.TryAdd(markers[i].Node, questionParamIndices[i]))
            {
                return null;
            }
        }
        return map;
    }

    private static void CollectQuestionMarkers(SelectSyntax select, List<(int GlobalOffset, SyntaxNode Node)> markers)
    {
        for (int i = 0; i < select.Items.Count; i++)
        {
            CollectQuestionMarkersInFragment(select.Items[i].Expression, markers);
        }
        for (int i = 0; i < select.From.Count; i++)
        {
            CollectQuestionMarkersInSource(select.From[i], markers);
        }
        CollectQuestionMarkersInFragment(select.Where, markers);
        for (int i = 0; i < select.GroupBy.Count; i++)
        {
            CollectQuestionMarkersInFragment(select.GroupBy[i], markers);
        }
        CollectQuestionMarkersInFragment(select.Having, markers);
        for (int i = 0; i < select.OrderBy.Count; i++)
        {
            CollectQuestionMarkersInFragment(select.OrderBy[i].Expression, markers);
        }
        if (select.Crosstab is { } xt)
        {
            CollectQuestionMarkersInFragment(xt.Transform, markers);
            CollectQuestionMarkersInFragment(xt.Pivot, markers);
        }
    }

    private static void CollectQuestionMarkersInSource(SourceSyntax source, List<(int GlobalOffset, SyntaxNode Node)> markers)
    {
        if (source is JoinSource js)
        {
            CollectQuestionMarkersInSource(js.Left, markers);
            CollectQuestionMarkersInSource(js.Right, markers);
            CollectQuestionMarkersInFragment(js.On, markers);
        }
        else if (source is SubquerySource sq)
        {
            CollectQuestionMarkers(sq.Query, markers);
        }
    }

    private static void CollectQuestionMarkersInFragment(Fragment? fragment, List<(int GlobalOffset, SyntaxNode Node)> markers)
    {
        if (fragment is not null)
        {
            CollectQuestionMarkersInNode(fragment.Syntax.Root, fragment.Start, markers);
        }
    }

    private static void CollectQuestionMarkersInNode(SyntaxNode? node, int fragmentStart, List<(int GlobalOffset, SyntaxNode Node)> markers)
    {
        if (node is null)
        {
            return;
        }
        if (node.Kind == SyntaxKind.Name && node.IsParameterMarker && node.Text == "?")
        {
            markers.Add((fragmentStart + node.Offset, node));
            return;
        }
        if (node.Subquery is SelectSyntax nested)
        {
            CollectQuestionMarkers(nested, markers);
        }
        if (node.Left is not null)
        {
            CollectQuestionMarkersInNode(node.Left, fragmentStart, markers);
        }
        if (node.Right is not null)
        {
            CollectQuestionMarkersInNode(node.Right, fragmentStart, markers);
        }
        for (int i = 0; i < node.Items.Count; i++)
        {
            CollectQuestionMarkersInNode(node.Items[i], fragmentStart, markers);
        }
    }

    private static void ExtractPredicateColumnConstraints(
        ImmutableArray<LogicalPredicate> predicates,
        int sourceSlot,
        TableDefinition table,
        BoundSelect bound,
        HashSet<int> eqCols,
        HashSet<int> rangeCols,
        Dictionary<int, int> multiSeekCols,
        Dictionary<int, List<SargableBoundSpec>> eqBoundsByCol,
        Dictionary<int, List<SargableBoundSpec>> rangeBoundsByCol,
        Dictionary<int, List<SargableBoundSpec>> multiSeekBoundsByCol,
        ref bool hasNullCheckPred)
    {
        if (predicates.IsDefaultOrEmpty)
        {
            return;
        }
        Dictionary<SyntaxNode, int>? positionalMap = BuildPositionalParamIndexByNode(bound);
        for (int i = 0; i < predicates.Length; i++)
        {
            SyntaxNode node = predicates[i].Syntax;
            if (ContainsIsNull(node))
            {
                hasNullCheckPred = true;
            }
            switch (node.Kind)
            {
                case SyntaxKind.IsNull:
                    break;

                case SyntaxKind.Binary when node.Left is not null && node.Right is not null:
                    {
                        if (node.Operation == ScalarOperation.Or)
                        {
                            if (TryExtractSingleColumnOrEqualities(node, sourceSlot, bound, positionalMap, out int orColPhys, out List<SargableBoundSpec>? orBounds)
                                && orBounds is { Count: >= 2 })
                            {
                                multiSeekCols[orColPhys] = multiSeekCols.TryGetValue(orColPhys, out int prev)
                                    ? Math.Min(prev, orBounds.Count)
                                    : orBounds.Count;
                                if (!multiSeekBoundsByCol.ContainsKey(orColPhys) || orBounds.Count < multiSeekBoundsByCol[orColPhys].Count)
                                {
                                    multiSeekBoundsByCol[orColPhys] = orBounds;
                                }
                            }
                            break;
                        }
                        if (node.Operation is ScalarOperation.Equal or ScalarOperation.Less or ScalarOperation.LessOrEqual or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual
                            && TryMatchColumnBound(node.Left, node.Right, node.Operation, sourceSlot, bound, positionalMap, out ColumnDescriptor? col, out SargableBoundSpec? spec)
                            && col is not null && spec is not null)
                        {
                            if (spec.Operator == SargableBoundOperator.Equal)
                            {
                                eqCols.Add(col.PhysicalNumber);
                                AddBound(eqBoundsByCol, col.PhysicalNumber, spec);
                            }
                            else
                            {
                                rangeCols.Add(col.PhysicalNumber);
                                AddBound(rangeBoundsByCol, col.PhysicalNumber, spec);
                            }
                        }
                        break;
                    }

                case SyntaxKind.Between when !node.Negated && node.Left is not null && node.Items.Count == 2:
                    {
                        if (TryResolveScanColumn(node.Left, sourceSlot, bound.Sources, bound.Parameters, out ColumnDescriptor? col)
                            && col is not null
                            && col.TypeCode != NativeTypes.Guid
                            && IsColumnSargableForBound(col, bound, isEquality: false)
                            && TryBuildSargableBoundSpec(node.Items[0], SargableBoundOperator.GreaterThanOrEqual, col, bound, positionalMap, out SargableBoundSpec? loSpec)
                            && TryBuildSargableBoundSpec(node.Items[1], SargableBoundOperator.LessThanOrEqual, col, bound, positionalMap, out SargableBoundSpec? hiSpec)
                            && loSpec is not null && hiSpec is not null)
                        {
                            int betweenGroup = i + 1;
                            rangeCols.Add(col.PhysicalNumber);
                            AddBound(rangeBoundsByCol, col.PhysicalNumber, loSpec with { BetweenGroupId = betweenGroup });
                            AddBound(rangeBoundsByCol, col.PhysicalNumber, hiSpec with { BetweenGroupId = betweenGroup });
                        }
                        break;
                    }

                case SyntaxKind.In when !node.Negated && node.Left is not null && node.Items.Count > 0:
                    {
                        if (TryResolveScanColumn(node.Left, sourceSlot, bound.Sources, bound.Parameters, out ColumnDescriptor? col)
                            && col is not null
                            && IsColumnSargableForBound(col, bound, isEquality: true))
                        {
                            var bounds = new List<SargableBoundSpec>(node.Items.Count);
                            bool allValid = true;
                            for (int k = 0; k < node.Items.Count; k++)
                            {
                                SyntaxNode item = node.Items[k];
                                if (item.Kind == SyntaxKind.Literal && item.Literal == LiteralKind.Null)
                                {
                                    continue;
                                }
                                if (!TryBuildSargableBoundSpec(item, SargableBoundOperator.InListElement, col, bound, positionalMap, out SargableBoundSpec? itemSpec)
                                    || itemSpec is null)
                                {
                                    allValid = false;
                                    break;
                                }
                                bounds.Add(itemSpec);
                            }
                            if (allValid && bounds.Count == 1)
                            {
                                eqCols.Add(col.PhysicalNumber);
                                AddBound(eqBoundsByCol, col.PhysicalNumber, bounds[0] with { Operator = SargableBoundOperator.Equal });
                            }
                            else if (allValid && bounds.Count >= 2)
                            {
                                multiSeekCols[col.PhysicalNumber] = bounds.Count;
                                multiSeekBoundsByCol[col.PhysicalNumber] = bounds;
                            }
                        }
                        break;
                    }
            }
        }
    }

    internal static bool TryExtractSingleColumnOrEqualities(
        SyntaxNode node,
        int sourceSlot,
        IReadOnlyList<SourceSlot> sources,
        out int columnPhysicalNumber,
        out int keyCount)
    {
        columnPhysicalNumber = -1;
        keyCount = 0;
        var disjuncts = new List<SyntaxNode>(4);
        FlattenOr(node, disjuncts);
        if (disjuncts.Count < 2)
        {
            return false;
        }
        int targetPhys = -1;
        for (int i = 0; i < disjuncts.Count; i++)
        {
            SyntaxNode d = disjuncts[i];
            if (d.Kind != SyntaxKind.Binary
                || d.Operation != ScalarOperation.Equal
                || !TryMatchColumnLiteral(d.Left, d.Right, sourceSlot, sources, out ColumnDescriptor? col, out _)
                || col is null)
            {
                return false;
            }
            if (targetPhys < 0)
            {
                targetPhys = col.PhysicalNumber;
            }
            else if (targetPhys != col.PhysicalNumber)
            {
                return false;
            }
        }
        columnPhysicalNumber = targetPhys;
        keyCount = disjuncts.Count;
        return true;
    }

    private static bool TryExtractSingleColumnOrEqualities(
        SyntaxNode node,
        int sourceSlot,
        BoundSelect bound,
        Dictionary<SyntaxNode, int>? positionalMap,
        out int columnPhysicalNumber,
        out List<SargableBoundSpec>? bounds)
    {
        columnPhysicalNumber = -1;
        bounds = null;
        var disjuncts = new List<SyntaxNode>(4);
        FlattenOr(node, disjuncts);
        if (disjuncts.Count < 2)
        {
            return false;
        }
        int targetPhys = -1;
        var collected = new List<SargableBoundSpec>(disjuncts.Count);
        for (int i = 0; i < disjuncts.Count; i++)
        {
            SyntaxNode d = disjuncts[i];
            if (d.Kind != SyntaxKind.Binary
                || d.Operation != ScalarOperation.Equal
                || !TryMatchColumnBound(d.Left, d.Right, ScalarOperation.Equal, sourceSlot, bound, positionalMap, out ColumnDescriptor? col, out SargableBoundSpec? spec)
                || col is null || spec is null)
            {
                return false;
            }
            if (targetPhys < 0)
            {
                targetPhys = col.PhysicalNumber;
            }
            else if (targetPhys != col.PhysicalNumber)
            {
                return false;
            }
            collected.Add(spec with { Operator = SargableBoundOperator.InListElement });
        }
        columnPhysicalNumber = targetPhys;
        bounds = collected;
        return true;
    }

    internal static void FlattenOr(SyntaxNode node, List<SyntaxNode> output)
    {
        if (node.Kind == SyntaxKind.Binary && node.Operation == ScalarOperation.Or && node.Left is not null && node.Right is not null)
        {
            FlattenOr(node.Left, output);
            FlattenOr(node.Right, output);
            return;
        }
        output.Add(node);
    }

    private static bool TryMatchColumnBound(
        SyntaxNode? left,
        SyntaxNode? right,
        ScalarOperation op,
        int sourceSlot,
        BoundSelect bound,
        Dictionary<SyntaxNode, int>? positionalMap,
        out ColumnDescriptor? column,
        out SargableBoundSpec? boundSpec)
    {
        column = null;
        boundSpec = null;
        if (left is null || right is null)
        {
            return false;
        }
        bool isEquality = op == ScalarOperation.Equal;
        if (TryResolveScanColumn(left, sourceSlot, bound.Sources, bound.Parameters, out ColumnDescriptor? lc)
            && lc is not null
            && IsColumnSargableForBound(lc, bound, isEquality)
            && TryBuildSargableBoundSpec(right, MapComparisonOp(op, flipped: false), lc, bound, positionalMap, out SargableBoundSpec? rSpec)
            && rSpec is not null)
        {
            column = lc;
            boundSpec = rSpec;
            return true;
        }
        if (TryResolveScanColumn(right, sourceSlot, bound.Sources, bound.Parameters, out ColumnDescriptor? rc)
            && rc is not null
            && IsColumnSargableForBound(rc, bound, isEquality)
            && TryBuildSargableBoundSpec(left, MapComparisonOp(op, flipped: true), rc, bound, positionalMap, out SargableBoundSpec? lSpec)
            && lSpec is not null)
        {
            column = rc;
            boundSpec = lSpec;
            return true;
        }
        return false;
    }

    private static SargableBoundOperator MapComparisonOp(ScalarOperation op, bool flipped) => (op, flipped) switch
    {
        (ScalarOperation.Equal, _) => SargableBoundOperator.Equal,
        (ScalarOperation.Greater, false) or (ScalarOperation.Less, true) => SargableBoundOperator.GreaterThan,
        (ScalarOperation.GreaterOrEqual, false) or (ScalarOperation.LessOrEqual, true) => SargableBoundOperator.GreaterThanOrEqual,
        (ScalarOperation.Less, false) or (ScalarOperation.Greater, true) => SargableBoundOperator.LessThan,
        (ScalarOperation.LessOrEqual, false) or (ScalarOperation.GreaterOrEqual, true) => SargableBoundOperator.LessThanOrEqual,
        _ => SargableBoundOperator.Equal,
    };

    private static bool IsColumnSargableForBound(ColumnDescriptor col, BoundSelect bound, bool isEquality)
    {
        if (col.CalculatedResultType is not null)
        {
            return false;
        }
        if (col.TypeCode is NativeTypes.Binary or NativeTypes.Ole or NativeTypes.Memo or NativeTypes.Complex or NativeTypes.ExtendedDateTime)
        {
            return false;
        }
        if (col.TypeCode == NativeTypes.Guid && !isEquality)
        {
            return false;
        }
        if (IndexKeys.IsText(col.TypeCode))
        {
            if (bound.Context.Compare != TextCompareMode.Database || !IsSupportedTextSortForSeek(col))
            {
                return false;
            }
            if (bound.Context.DatabaseOrder is DatabaseCollation dbCol
                && col.TextSort is { } colSort
                && colSort != dbCol.Order)
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryBuildSargableBoundSpec(
        SyntaxNode valueNode,
        SargableBoundOperator op,
        ColumnDescriptor col,
        BoundSelect bound,
        Dictionary<SyntaxNode, int>? positionalMap,
        out SargableBoundSpec? spec)
    {
        spec = null;
        SemanticContractClassifier.ComparisonDomain colDom = SemanticContractClassifier.NativeTypeToDomain(col.TypeCode);

        // 1. Compile-time literal constant (or negated numeric literal) — Gate 4 B-2: verify domain compatibility!
        if (IsNonNullLiteralOrNegatedNumber(valueNode))
        {
            SemanticContractClassifier.ComparisonDomain litDom = SemanticContractClassifier.InferComparisonDomain(
                valueNode, bound.Sources, parameters: bound.Parameters);
            if (litDom == SemanticContractClassifier.ComparisonDomain.Unknown || litDom != colDom)
            {
                return false;
            }
            spec = SargableBoundSpec.Literal(
                op,
                col.PhysicalNumber,
                valueNode,
                literalConstant: SargableBoundResolver.TryCreateLiteralConstant(valueNode));
            return true;
        }

        // 2. Query parameter slot (`[p]`, `p`, or positional `?`)
        if (TryMatchParameterSlot(valueNode, col, bound, positionalMap, out int paramIndex, out QueryParameter? qp)
            && qp is not null)
        {
            // Normalize bracketed parameter names (`[p]` -> `p`) via QueryParameter.Key.
            spec = SargableBoundSpec.ParameterSlot(op, col.PhysicalNumber, paramIndex, qp.Key, qp.DaoType, valueNode);
            return true;
        }

        // 3. Column-free PureTotal expression evaluated once at Operator.Open (Book II-11 §3, Gate 4 B-2):
        //    - Every Name in the subtree MUST be a valid domain-compatible parameter in `bound.Parameters`
        //      (blocks correlated outer refs like `C.CustId` and rejected Binary/Ole declared parameters!).
        //    - Inferred comparison domain MUST equal `colDom` (NEVER accept ComparisonDomain.Unknown!).
        if (valueNode.Kind != SyntaxKind.Literal
            && AllNamesInSubtreeAreValidParameters(valueNode, col, bound, positionalMap)
            && SemanticContractClassifier.ClassifySyntax(valueNode, bound.Sources, parameters: bound.Parameters) == EffectClass.PureTotal)
        {
            SemanticContractClassifier.ComparisonDomain exprDom = SemanticContractClassifier.InferComparisonDomain(
                valueNode, bound.Sources, parameters: bound.Parameters);
            if (exprDom != SemanticContractClassifier.ComparisonDomain.Unknown && exprDom == colDom)
            {
                ExpressionProgram? compiled = TryCompilePureExpressionProgram(valueNode, bound, positionalMap);
                spec = SargableBoundSpec.PureExpr(op, col.PhysicalNumber, valueNode, compiledExpression: compiled);
                return true;
            }
        }

        return false;
    }

    private sealed class ParameterOnlySchema(BoundSelect bound, Dictionary<SyntaxNode, int>? positionalMap) : ExpressionSchema
    {
        public override SlotBinding? Substitute(SyntaxNode node)
        {
            if (node.Kind != SyntaxKind.Name || string.IsNullOrEmpty(node.Text))
            {
                return null;
            }
            if (node.IsParameterMarker && node.Text == "?")
            {
                if (positionalMap is not null
                    && positionalMap.TryGetValue(node, out int posIdx)
                    && (uint)posIdx < (uint)bound.Parameters.Count)
                {
                    return new SlotBinding(
                        Slot: BoundSelect.ParameterSlot0 + posIdx,
                        Declared: VarType.Empty,
                        Type: StaticType.Value,
                        Origin: OperandOrigin.Parameter,
                        IsDeclaredParameter: bound.Parameters[posIdx].Declared,
                        Arena: SlotArenaKind.Param,
                        ArenaIndex: posIdx);
                }
                return null;
            }
            string name = NullSafety.StripBrackets(node.Text);
            for (int i = 0; i < bound.Parameters.Count; i++)
            {
                if (bound.Parameters[i].Is(name))
                {
                    return new SlotBinding(
                        Slot: BoundSelect.ParameterSlot0 + i,
                        Declared: VarType.Empty,
                        Type: StaticType.Value,
                        Origin: OperandOrigin.Parameter,
                        IsDeclaredParameter: bound.Parameters[i].Declared,
                        Arena: SlotArenaKind.Param,
                        ArenaIndex: i);
                }
            }
            return null;
        }
    }

    private static ExpressionProgram? TryCompilePureExpressionProgram(
        SyntaxNode valueNode,
        BoundSelect bound,
        Dictionary<SyntaxNode, int>? positionalMap)
    {
        var schema = new ParameterOnlySchema(bound, positionalMap);
        return ExpressionProgram.Bind(valueNode, schema, bound.Context, out _);
    }

    private sealed class SingleSlotPredicateSchema(
        SourceSlot slot,
        BoundSelect bound,
        Dictionary<SyntaxNode, int>? positionalMap) : ExpressionSchema(slot.Table)
    {
        public override bool IsWhereContext => true;

        public override SlotBinding? Substitute(SyntaxNode node)
        {
            if (node.Kind != SyntaxKind.Name || string.IsNullOrEmpty(node.Text))
            {
                return null;
            }
            if (node.IsParameterMarker)
            {
                if (node.Text == "?"
                    && positionalMap is not null
                    && positionalMap.TryGetValue(node, out int posIdx)
                    && (uint)posIdx < (uint)bound.Parameters.Count)
                {
                    QueryParameter qp = bound.Parameters[posIdx];
                    return BuildParamSlotBinding(posIdx, qp);
                }
                return null;
            }

            string rawName = node.Text;
            string stripped = NullSafety.StripBrackets(rawName);

            // Match SourceScope precedence: declared parameters shadow columns; undeclared parameters match only when not a column of this slot.
            for (int i = 0; i < bound.Parameters.Count; i++)
            {
                QueryParameter dp = bound.Parameters[i];
                if (dp.Declared && dp.Is(stripped))
                {
                    return BuildParamSlotBinding(i, dp);
                }
            }

            if (ResolveSlotColumn(rawName) is not null)
            {
                return null;
            }

            for (int i = 0; i < bound.Parameters.Count; i++)
            {
                QueryParameter up = bound.Parameters[i];
                if (!up.Declared && up.Is(stripped))
                {
                    return BuildParamSlotBinding(i, up);
                }
            }

            return null;
        }

        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            if (ResolveSlotColumn(name) is { } col)
            {
                failure = null;
                return new ColumnBinding(0, col);
            }
            failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3070, ExpressionMessages.UnknownName(name)) with { Subject = name };
            return null;
        }

        private ColumnDescriptor? ResolveSlotColumn(string name)
        {
            int sep = name.LastIndexOf('.');
            if (sep > 0)
            {
                string qualifier = NullSafety.StripBrackets(name[..sep]);
                string field = NullSafety.StripBrackets(name[(sep + 1)..]);
                return string.Equals(slot.ScopeName, qualifier, StringComparison.OrdinalIgnoreCase)
                    ? slot.Column(field)
                    : null;
            }
            return slot.Column(NullSafety.StripBrackets(name));
        }

        private static SlotBinding BuildParamSlotBinding(int index, QueryParameter qp)
        {
            bool isGuid = qp.DaoType == 15;
            return new SlotBinding(
                Slot: BoundSelect.ParameterSlot0 + index,
                Declared: qp.Declaring,
                Type: qp.DaoType == 1 ? StaticType.Boolean : StaticType.Value,
                Origin: OperandOrigin.Parameter,
                IsExtendedDateTime: qp.DaoType is 20 or 26,
                IsGuid: isGuid,
                AllowBareBinary: qp.DaoType is 9 or 11,
                IsDeclaredParameter: qp.Declared,
                AllowBareGuid: isGuid,
                Arena: SlotArenaKind.Param,
                ArenaIndex: index);
        }
    }

    /// <summary>
    /// Compiles leading <see cref="EffectClass.PureTotal"/> single-slot pushed predicates into a cache-safe,
    /// self-contained <see cref="ExpressionProgram"/> bound to source 0 of <paramref name="sourceSlot"/> so
    /// multi-table join leaves execute selective filters directly below joins (Book II-11 §34 Rule 3, Wave W225).
    /// </summary>
    internal static ExpressionProgram? TryCompileSingleSlotPredicates(
        ImmutableArray<LogicalPredicate> predicates,
        int sourceSlot,
        BoundSelect bound,
        out bool coversAllPredicates)
    {
        coversAllPredicates = false;
        if (predicates.IsDefaultOrEmpty
            || (uint)sourceSlot >= (uint)bound.Sources.Count
            || bound.Sources[sourceSlot].Subquery is not null
            || bound.ComplexExpansionList.Count > 0
            || bound.HostContext is not null)
        {
            return null;
        }

        SyntaxNode? combined = null;
        int compiledCount = 0;
        for (int i = 0; i < predicates.Length; i++)
        {
            LogicalPredicate pred = predicates[i];
            if (!pred.IsPureTotal)
            {
                break;
            }
            if (pred.ReferencedSlots.Count != 1 || !pred.ReferencedSlots.Contains(sourceSlot))
            {
                continue;
            }
            compiledCount++;
            combined = combined is null
                ? pred.Syntax
                : new SyntaxNode
                {
                    Kind = SyntaxKind.Binary,
                    Operation = ScalarOperation.And,
                    Left = combined,
                    Right = pred.Syntax,
                };
        }

        if (combined is null)
        {
            return null;
        }

        Dictionary<SyntaxNode, int>? positionalMap = BuildPositionalParamIndexByNode(bound);
        var schema = new SingleSlotPredicateSchema(bound.Sources[sourceSlot], bound, positionalMap);
        ExpressionProgram? program = ExpressionProgram.Bind(combined, schema, bound.Context, out _);
        if (program is null
            || program.UsesSubqueries
            || program.UsesDomainFunctions
            || program.HasVolatileOrHostCall
            || program.BoundHostFunctions.Count > 0
            || program.HostContext is not null
            || program.UsesSlotInRange(0, BoundSelect.ParameterSlot0))
        {
            return null;
        }

        for (int i = 0; i < program.Fields.Count; i++)
        {
            if (program.Fields[i].Source != 0)
            {
                return null;
            }
        }

        coversAllPredicates = compiledCount == predicates.Length;
        return program;
    }

    private static bool TryMatchParameterSlot(
        SyntaxNode node,
        ColumnDescriptor col,
        BoundSelect bound,
        Dictionary<SyntaxNode, int>? positionalMap,
        out int paramIndex,
        out QueryParameter? parameter)
    {
        paramIndex = -1;
        parameter = null;
        if (node.Kind != SyntaxKind.Name || string.IsNullOrEmpty(node.Text) || bound.Parameters.Count == 0)
        {
            return false;
        }

        // Gate 4 M-3: resolve positional `?` strictly by exact SyntaxNode ordered by global AST offset.
        if (node.IsParameterMarker && node.Text == "?")
        {
            if (positionalMap is not null
                && positionalMap.TryGetValue(node, out int posIdx)
                && (uint)posIdx < (uint)bound.Parameters.Count)
            {
                paramIndex = posIdx;
                parameter = bound.Parameters[posIdx];
                return true;
            }
            return false;
        }

        if (node.Text.Contains('.', StringComparison.Ordinal))
        {
            return false;
        }

        string name = NullSafety.StripBrackets(node.Text);
        int matchedIdx = -1;
        for (int i = 0; i < bound.Parameters.Count; i++)
        {
            if (bound.Parameters[i].Is(name))
            {
                if (matchedIdx >= 0)
                {
                    return false;
                }
                matchedIdx = i;
            }
        }
        if (matchedIdx < 0)
        {
            return false;
        }

        QueryParameter qp = bound.Parameters[matchedIdx];
        if (!qp.Declared)
        {
            // Undeclared parameter must not shadow any source column.
            if (NullSafety.TryResolveColumn(node.Text, bound.Sources, out _, out _, out _))
            {
                return false;
            }
        }
        else
        {
            // Declared parameter must match the indexed column's comparison domain (e.g. avoid Text/Binary param on Long).
            SemanticContractClassifier.ComparisonDomain pDom = SemanticContractClassifier.FieldTypeToDomain(qp.DaoType);
            SemanticContractClassifier.ComparisonDomain cDom = SemanticContractClassifier.NativeTypeToDomain(col.TypeCode);
            if (pDom == SemanticContractClassifier.ComparisonDomain.Unknown || pDom != cDom)
            {
                return false;
            }
        }

        paramIndex = matchedIdx;
        parameter = qp;
        return true;
    }

    private static bool AllNamesInSubtreeAreValidParameters(
        SyntaxNode node,
        ColumnDescriptor col,
        BoundSelect bound,
        Dictionary<SyntaxNode, int>? positionalMap)
    {
        if (node.Kind == SyntaxKind.Name)
        {
            return TryMatchParameterSlot(node, col, bound, positionalMap, out _, out _);
        }
        if (node.Left is not null && !AllNamesInSubtreeAreValidParameters(node.Left, col, bound, positionalMap))
        {
            return false;
        }
        if (node.Right is not null && !AllNamesInSubtreeAreValidParameters(node.Right, col, bound, positionalMap))
        {
            return false;
        }
        for (int i = 0; i < node.Items.Count; i++)
        {
            if (!AllNamesInSubtreeAreValidParameters(node.Items[i], col, bound, positionalMap))
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryMatchColumnLiteral(
        SyntaxNode? left,
        SyntaxNode? right,
        int sourceSlot,
        IReadOnlyList<SourceSlot> sources,
        out ColumnDescriptor? column,
        out bool flipped)
    {
        column = null;
        flipped = false;
        if (left is null || right is null)
        {
            return false;
        }
        if (TryResolveScanColumn(left, sourceSlot, sources, out ColumnDescriptor? lc) && IsNonNullLiteralOrNegatedNumber(right))
        {
            column = lc;
            return true;
        }
        if (TryResolveScanColumn(right, sourceSlot, sources, out ColumnDescriptor? rc) && IsNonNullLiteralOrNegatedNumber(left))
        {
            column = rc;
            flipped = true;
            return true;
        }
        return false;
    }

    private static bool IsNonNullLiteralOrNegatedNumber(SyntaxNode node) =>
        (node.Kind == SyntaxKind.Literal && node.Literal != LiteralKind.Null)
        || (node.Kind == SyntaxKind.Unary && node.Operation == ScalarOperation.Negate && node.Left is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number });

    private static bool TryResolveScanColumn(
        SyntaxNode node,
        int sourceSlot,
        IReadOnlyList<SourceSlot> sources,
        out ColumnDescriptor? column) =>
        TryResolveScanColumn(node, sourceSlot, sources, parameters: null, out column);

    private static bool TryResolveScanColumn(
        SyntaxNode node,
        int sourceSlot,
        IReadOnlyList<SourceSlot> sources,
        IReadOnlyList<QueryParameter>? parameters,
        out ColumnDescriptor? column)
    {
        column = null;
        if (node.Kind != SyntaxKind.Name || node.IsParameterMarker || string.IsNullOrEmpty(node.Text))
        {
            return false;
        }
        if (parameters is { Count: > 0 })
        {
            string unbracketed = NullSafety.StripBrackets(node.Text);
            for (int i = 0; i < parameters.Count; i++)
            {
                if (parameters[i].Declared && parameters[i].Is(unbracketed))
                {
                    return false;
                }
            }
        }
        if (NullSafety.TryResolveColumn(node.Text, sources, out int slot, out ColumnDescriptor? col, out _)
            && slot == sourceSlot
            && col is not null)
        {
            column = col;
            return true;
        }
        return false;
    }

    private static bool IndexContainsAllRequiredColumns(
        TableDefinition table,
        PhysicalIndex index,
        ImmutableHashSet<int> requiredOrdinals)
    {
        if (requiredOrdinals.Count == 0)
        {
            return false;
        }
        foreach (int ord in requiredOrdinals)
        {
            if (ord < 0 || ord >= table.Columns.Count)
            {
                return false;
            }
            int physNum = table.Columns[ord].PhysicalNumber;
            bool found = false;
            for (int i = 0; i < index.Columns.Count; i++)
            {
                if (index.Columns[i].PhysicalNumber == physNum)
                {
                    found = true;
                    break;
                }
            }
            if (!found)
            {
                return false;
            }
        }
        return true;
    }

    private static bool IndexCoversRequiredColumnsLosslessly(
        TableDefinition table,
        PhysicalIndex index,
        ImmutableHashSet<int> requiredOrdinals)
    {
        if (!IndexContainsAllRequiredColumns(table, index, requiredOrdinals))
        {
            return false;
        }
        // Every column in the index up to the furthest required column MUST be lossless so key decoding stays exact!
        foreach (int ord in requiredOrdinals)
        {
            if (!CatalogStatisticsProvider.IsLosslessCoveringColumn(table.Columns[ord]))
            {
                return false;
            }
        }
        return CatalogStatisticsProvider.IsLosslessCoveringIndex(table, index);
    }

    internal static bool IsSupportedTextSortForSeek(ColumnDescriptor col)
    {
        if (!IndexKeys.IsText(col.TypeCode))
        {
            return true;
        }
        return col.TextSort is { } order && SortDescriptors.For(order, out _) is not null;
    }

    private static bool HasBothLowerAndUpperRangeBounds(int colPhys, Dictionary<int, List<SargableBoundSpec>> rangeBoundsByCol)
    {
        if (!rangeBoundsByCol.TryGetValue(colPhys, out List<SargableBoundSpec>? list) || list.Count < 2)
        {
            return false;
        }
        bool hasLower = false;
        bool hasUpper = false;
        for (int i = 0; i < list.Count; i++)
        {
            SargableBoundOperator op = list[i].Operator;
            if (op is SargableBoundOperator.GreaterThan or SargableBoundOperator.GreaterThanOrEqual)
            {
                hasLower = true;
            }
            else if (op is SargableBoundOperator.LessThan or SargableBoundOperator.LessThanOrEqual)
            {
                hasUpper = true;
            }
        }
        return hasLower && hasUpper;
    }

    private static double EstimateIndexSeekSelectivity(int matchedPrefix, bool hasRange, IndexStatistics? idxStats, double totalRows, bool hasBothRangeBounds = false)
    {
        double sel = 1.0;
        if (matchedPrefix > 0)
        {
            if (idxStats is not null && idxStats.IsUnique && matchedPrefix >= idxStats.ColumnPhysicalNumbers.Length)
            {
                return Math.Clamp(1.0 / Math.Max(1.0, totalRows), 1e-6, 1.0);
            }
            double ndv = idxStats is not null && idxStats.EstimatedNdv > 0
                ? idxStats.EstimatedNdv
                : Math.Max(10.0, Math.Sqrt(totalRows));
            sel = Math.Clamp(1.0 / ndv, 1e-6, 1.0);
            if (matchedPrefix > 1)
            {
                sel *= Math.Pow(0.25, matchedPrefix - 1);
            }
        }
        if (hasRange)
        {
            sel *= hasBothRangeBounds ? 0.10 : 0.25;
        }
        return Math.Clamp(sel, 1e-6, 1.0);
    }

    private static PhysicalOrderProperty BuildIndexOrderProperty(
        TableDefinition table,
        PhysicalIndex pi,
        int sourceSlot,
        bool reversed,
        DatabaseCollation? dbCollation = null)
    {
        var keys = ImmutableArray.CreateBuilder<OrderKeyRequirement>(pi.Columns.Count);
        for (int i = 0; i < pi.Columns.Count; i++)
        {
            IndexColumn ic = pi.Columns[i];
            ColumnDescriptor? cd = CatalogStatisticsProvider.FindColumnByPhysicalNumber(table, ic.PhysicalNumber);
            if (cd is null)
            {
                break;
            }
            // Gate 4 M-2: 0-byte VARBINARY sorts LAST in SQL ORDER BY (r-q74), contradicting B-tree [0x7F] order!
            if (cd.TypeCode == NativeTypes.Binary)
            {
                break;
            }
            // Gate 4 M-2: verify every participating Text/Memo column has supported TextSort matching dbCollation!
            if (IndexKeys.IsText(cd.TypeCode))
            {
                if (!IsSupportedTextSortForSeek(cd))
                {
                    break;
                }
                if (dbCollation is not null && cd.TextSort is { } colOrder && colOrder != dbCollation.Order)
                {
                    break;
                }
            }
            bool desc = reversed ? ic.Ascending : !ic.Ascending;
            keys.Add(new OrderKeyRequirement(
                ExpressionText: cd.Name,
                Descending: desc,
                MemoPrefix: cd.TypeCode == NativeTypes.Memo,
                IsGuid: cd.TypeCode == NativeTypes.Guid,
                SourceSlot: sourceSlot,
                ColumnPhysicalNumber: ic.PhysicalNumber));
        }
        return PhysicalOrderProperty.FromIndex(pi.Number, reversed, keys.ToImmutable());
    }

    internal static SqlCostBreakdown AddCosts(SqlCostBreakdown a, SqlCostBreakdown b) => new(
        Family: a.Family,
        PageReadCost: a.PageReadCost + b.PageReadCost,
        DecodeCopyCost: a.DecodeCopyCost + b.DecodeCopyCost,
        ScalarCost: a.ScalarCost + b.ScalarCost,
        ComparisonHashCost: a.ComparisonHashCost + b.ComparisonHashCost,
        TempIoCost: a.TempIoCost + b.TempIoCost,
        RetentionCost: a.RetentionCost + b.RetentionCost,
        CrossingCost: a.CrossingCost + b.CrossingCost,
        PlanConstructionCost: a.PlanConstructionCost + b.PlanConstructionCost,
        TotalNetCost: a.TotalNetCost + b.TotalNetCost,
        LowerBoundCost: a.LowerBoundCost + b.LowerBoundCost,
        UpperBoundCost: a.UpperBoundCost + b.UpperBoundCost);
}
