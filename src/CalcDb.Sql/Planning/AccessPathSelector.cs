using System.Collections.Immutable;

using CalcDb.Expressions;
using CalcDb.Format;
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
    int? ExtremaColumnPhysicalNumber = null);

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
        int operatorId)
    {
        TableDefinition table = scan.Table;
        TableStatistics tableStats = _stats.GetTableStatistics(scan.TableName, table);
        double totalRows = Math.Max(1.0, tableStats.RowCount);
        double selectivity = _stats.EstimatePredicatesSelectivity(scan.PushedPredicates, bound.Sources, _ => tableStats);
        double estOutputRows = tableStats.RowCount == 0 ? 0.0 : Math.Max(1.0, totalRows * selectivity);

        var candidates = new List<AccessPathCandidate>(8);
        var decisions = new List<RewriteDecision>(4);

        // 1. Always-admissible baseline: TableScan
        var scanCounts = new EstimatedOperationCounts(
            NativePageReads: tableStats.EstimatedDataPages,
            BytesDecodedOrCopied: totalRows * tableStats.EstimatedAverageRowBytes,
            ScalarVisits: totalRows * Math.Max(1, scan.PushedPredicates.Length),
            ComparisonOrHashProbes: totalRows * scan.PushedPredicates.Length,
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
            Detail: scan.PushedPredicates.IsDefaultOrEmpty ? "full-scan" : $"full-scan, preds={scan.PushedPredicates.Length}"));

        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;

        // Pre-analyze single-table predicates for index seek, multi-seek (IN / OR), and covering eligibility.
        var eqCols = new HashSet<int>();
        var rangeCols = new HashSet<int>();
        var multiSeekCols = new Dictionary<int, int>(); // physColNum -> distinct key count
        bool hasNullCheckPred = false;
        ExtractPredicateColumnConstraints(scan.PushedPredicates, scan.SourceSlot, table, bound.Sources, eqCols, rangeCols, multiSeekCols, ref hasNullCheckPred);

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
                double seekSelectivity = EstimateIndexSeekSelectivity(matchedPrefix, hasTrailingRange, idxStats, totalRows);
                double seekRows = tableStats.RowCount == 0 ? 0.0 : Math.Max(1.0, totalRows * seekSelectivity);
                double indexPagesRead = treeHeight + Math.Max(1.0, leafPages * seekSelectivity);

                if (coversAllRequired)
                {
                    // Covering Index Scan/Seek: ZERO heap data page reads!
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
                        DeliveredOrder: indexOrder,
                        Detail: $"covering-seek idx#{pi.Number}(prefix={matchedPrefix}, range={hasTrailingRange})",
                        MatchedPrefixColumns: matchedPrefix,
                        HasRangeBound: hasTrailingRange,
                        HasResidualPredicates: scan.PushedPredicates.Length > matchedPrefix + (hasTrailingRange ? 1 : 0)));
                }
                else
                {
                    // Non-covering IndexSeek: index descent + leaf scan + heap RowId lookups.
                    // When ExactStorageOrder or HasOrderSensitiveAggregate is required, candidate RowIds are sorted
                    // in (Page, Row) storage order (matching CompositeIndexSeek / MultiIndexSeekOp), delivering StorageOrder!
                    bool sortCandidatesByRowId = desiredOrder.Kind == OrderRequirementKind.ExactStorageOrder
                        || desiredOrder.HasOrderSensitiveAggregate;
                    double rowIdSortProbes = sortCandidatesByRowId && seekRows > 1.0
                        ? seekRows * Math.Log2(seekRows)
                        : 0.0;
                    double heapPages = Math.Min(tableStats.EstimatedDataPages, seekRows);
                    var seekCounts = new EstimatedOperationCounts(
                        NativePageReads: indexPagesRead + heapPages,
                        BytesDecodedOrCopied: seekRows * tableStats.EstimatedAverageRowBytes,
                        ScalarVisits: seekRows * Math.Max(1, scan.PushedPredicates.Length),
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
                        Detail: $"seek idx#{pi.Number}(prefix={matchedPrefix}, range={hasTrailingRange}{(sortCandidatesByRowId ? ", sort=RowId" : "")})",
                        MatchedPrefixColumns: matchedPrefix,
                        HasRangeBound: hasTrailingRange,
                        HasResidualPredicates: scan.PushedPredicates.Length > matchedPrefix + (hasTrailingRange ? 1 : 0)));
                }
            }

            // 2b. MultiIndexSeek for `IN (v1..vk)` or `col = v1 OR col = v2 ...` on leading column (non-IgnoreNulls!)
            int leadPhys = pi.Columns[0].PhysicalNumber;
            if (leadSortSupported && multiSeekCols.TryGetValue(leadPhys, out int keyCount) && keyCount >= 2)
            {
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
                    Detail: $"multi-seek idx#{pi.Number}(keys={keyCount}, dedup=RowId)",
                    MultiSeekKeyCount: keyCount));
            }

            // 2c. Full CoveringIndexScan (no seek predicate, or non-leading covering scan) when lossless & cheaper than TableScan
            if (coversAllRequired && matchedPrefix == 0 && !hasTrailingRange)
            {
                var fullCovCounts = new EstimatedOperationCounts(
                    NativePageReads: leafPages,
                    BytesDecodedOrCopied: totalRows * (pi.Columns.Count * 8.0),
                    ScalarVisits: totalRows,
                    ComparisonOrHashProbes: totalRows * Math.Max(1, scan.PushedPredicates.Length),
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
                    ExtremaColumnPhysicalNumber: extrema.ExtremaColumnPhysicalNumber);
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
            {
                int opId = nextOpId++;
                AccessPathSelectionResult sel = SelectScanPath(scan, bound, desiredOrder, unitCosts, opId);
                decisions.AddRange(sel.Decisions);
                AccessPathCandidate w = sel.Selected;
                string segId = w.Index is not null
                    ? $"{w.Kind.ToString().ToLowerInvariant()}:{scan.TableName}#{w.Index.Number}"
                    : $"table-scan:{scan.TableName}";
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
                    ReverseIndexTraversal: w.ReverseTraversal);
            }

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
                    SortEliminated: child.SortEliminated);
            }

            case LogicalFilter filter:
            {
                PhysicalPlanNode child = LowerNodeWithDesiredOrder(filter.Child, bound, desiredOrder, unitCosts, ref nextOpId, decisions);
                int opId = nextOpId++;
                double sel = _stats.EstimatePredicatesSelectivity(filter.Predicates, bound.Sources);
                double outRows = child.EstimatedRows * sel;
                var counts = new EstimatedOperationCounts(0, 0, child.EstimatedRows * Math.Max(1, filter.Predicates.Length), child.EstimatedRows, 0, 0, 0, 0.15);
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
                    Children: [child]);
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
                            ExtremaColumnPhysicalNumber: extrema.ExtremaColumnPhysicalNumber);
                    }
                }
                PhysicalPlanNode child = LowerNode(agg.Child, bound, unitCosts, ref nextOpId, decisions);
                double outRows = agg.HasExplicitGroupBy ? Math.Max(1.0, Math.Sqrt(Math.Max(1.0, child.EstimatedRows))) : 1.0;
                var counts = new EstimatedOperationCounts(0, 0, child.EstimatedRows, child.EstimatedRows, 0, outRows * 64.0, 0, 0.3);
                return new PhysicalPlanNode(
                    OperatorId: opId,
                    Kind: PhysicalOperatorKind.Aggregate,
                    SegmentId: $"aggregate:{opId}",
                    SourceName: child.SourceName,
                    Detail: agg.FormatHeader(),
                    Contract: agg.Contract,
                    DeliveredOrder: PhysicalOrderProperty.Unordered,
                    EstimatedRows: outRows,
                    EstimatedCounts: counts,
                    Cost: AddCosts(child.Cost, _costModel.Estimate(counts, unitCosts)),
                    Children: [child]);
            }

            case LogicalDistinct dist:
            {
                PhysicalPlanNode child = LowerNode(dist.Child, bound, unitCosts, ref nextOpId, decisions);
                int opId = nextOpId++;
                double outRows = Math.Max(1.0, child.EstimatedRows * 0.5);
                var counts = new EstimatedOperationCounts(0, 0, child.EstimatedRows, child.EstimatedRows, 0, outRows * 48.0, 0, 0.25);
                return new PhysicalPlanNode(
                    OperatorId: opId,
                    Kind: PhysicalOperatorKind.Distinct,
                    SegmentId: $"distinct:{opId}",
                    SourceName: child.SourceName,
                    Detail: dist.IsDistinctRow ? "DISTINCTROW" : "DISTINCT",
                    Contract: dist.Contract,
                    DeliveredOrder: PhysicalOrderProperty.Unordered,
                    EstimatedRows: outRows,
                    EstimatedCounts: counts,
                    Cost: AddCosts(child.Cost, _costModel.Estimate(counts, unitCosts)),
                    Children: [child]);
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
                    TopWithTies: top.WithTies);
            }

            case LogicalJoin join:
            {
                BoundSelect rightBound = join.IsSubqueryJoin && join.RightSubqueryBound is not null
                    ? join.RightSubqueryBound
                    : bound;
                PhysicalPlanNode left = LowerNode(join.Left, bound, unitCosts, ref nextOpId, decisions);
                PhysicalPlanNode right = LowerNode(join.Right, rightBound, unitCosts, ref nextOpId, decisions);
                int opId = nextOpId++;
                double outRows = _stats.EstimateJoinCardinality(join.Kind, left.EstimatedRows, right.EstimatedRows);
                var counts = new EstimatedOperationCounts(0, 0, left.EstimatedRows + right.EstimatedRows, left.EstimatedRows * Math.Min(right.EstimatedRows, 64.0), 0, right.EstimatedRows * 48.0, 0, 0.5);
                return new PhysicalPlanNode(
                    OperatorId: opId,
                    Kind: PhysicalOperatorKind.NestedLoopJoin,
                    SegmentId: $"join:{opId}",
                    SourceName: $"{left.SourceName} x {right.SourceName}",
                    Detail: join.FormatHeader(),
                    Contract: join.Contract,
                    DeliveredOrder: PhysicalOrderProperty.Unordered,
                    EstimatedRows: outRows,
                    EstimatedCounts: counts,
                    Cost: AddCosts(AddCosts(left.Cost, right.Cost), _costModel.Estimate(counts, unitCosts)),
                    Children: [left, right],
                    JoinKind: join.Kind,
                    NullAwareAnti: join.NullAwareAnti);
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
                    DeliveredOrder: inner.DeliveredOrder,
                    EstimatedRows: inner.EstimatedRows,
                    EstimatedCounts: inner.EstimatedCounts,
                    Cost: inner.Cost,
                    Children: [inner]);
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
                    Children: [child, subPlan]);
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

    private static void ExtractPredicateColumnConstraints(
        ImmutableArray<LogicalPredicate> predicates,
        int sourceSlot,
        TableDefinition table,
        IReadOnlyList<SourceSlot> sources,
        HashSet<int> eqCols,
        HashSet<int> rangeCols,
        Dictionary<int, int> multiSeekCols,
        ref bool hasNullCheckPred)
    {
        if (predicates.IsDefaultOrEmpty)
        {
            return;
        }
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
                        if (TryExtractSingleColumnOrEqualities(node, sourceSlot, sources, out int orColPhys, out int keyCount))
                        {
                            multiSeekCols[orColPhys] = multiSeekCols.TryGetValue(orColPhys, out int prev) ? Math.Min(prev, keyCount) : keyCount;
                        }
                        break;
                    }
                    if (TryMatchColumnLiteral(node.Left, node.Right, sourceSlot, sources, out ColumnDescriptor? col, out bool flipped) && col is not null)
                    {
                        if (node.Operation == ScalarOperation.Equal)
                        {
                            eqCols.Add(col.PhysicalNumber);
                        }
                        else if (node.Operation is ScalarOperation.Less or ScalarOperation.LessOrEqual or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual)
                        {
                            rangeCols.Add(col.PhysicalNumber);
                        }
                    }
                    break;
                }

                case SyntaxKind.Between when !node.Negated && node.Left is not null && node.Items.Count == 2:
                {
                    if (TryResolveScanColumn(node.Left, sourceSlot, sources, out ColumnDescriptor? col) && col is not null
                        && node.Items[0].Kind == SyntaxKind.Literal && node.Items[1].Kind == SyntaxKind.Literal)
                    {
                        rangeCols.Add(col.PhysicalNumber);
                    }
                    break;
                }

                case SyntaxKind.In when !node.Negated && node.Left is not null && node.Items.Count > 0:
                {
                    if (TryResolveScanColumn(node.Left, sourceSlot, sources, out ColumnDescriptor? col) && col is not null
                        && node.Items.All(static item => item.Kind == SyntaxKind.Literal
                            || (item.Kind == SyntaxKind.Unary && item.Operation == ScalarOperation.Negate && item.Left is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number })))
                    {
                        int nonNullCount = 0;
                        for (int k = 0; k < node.Items.Count; k++)
                        {
                            if (!(node.Items[k].Kind == SyntaxKind.Literal && node.Items[k].Literal == LiteralKind.Null))
                            {
                                nonNullCount++;
                            }
                        }
                        if (nonNullCount == 1)
                        {
                            eqCols.Add(col.PhysicalNumber);
                        }
                        else if (nonNullCount >= 2)
                        {
                            multiSeekCols[col.PhysicalNumber] = nonNullCount;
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

    private static bool TryResolveScanColumn(SyntaxNode node, int sourceSlot, IReadOnlyList<SourceSlot> sources, out ColumnDescriptor? column)
    {
        column = null;
        if (node.Kind != SyntaxKind.Name || node.IsParameterMarker || string.IsNullOrEmpty(node.Text))
        {
            return false;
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

    private static bool IsSupportedTextSortForSeek(ColumnDescriptor col)
    {
        if (!IndexKeys.IsText(col.TypeCode))
        {
            return true;
        }
        return col.TextSort is { } order && SortDescriptors.For(order, out _) is not null;
    }

    private static double EstimateIndexSeekSelectivity(int matchedPrefix, bool hasRange, IndexStatistics? idxStats, double totalRows)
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
            sel *= 0.25;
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
