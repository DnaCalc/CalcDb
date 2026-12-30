using System.Collections.Concurrent;
using System.Collections.Immutable;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Sql.Specialization;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Planning;

/// <summary>
/// Cache invalidation key for zero-mutation advisory catalog statistics (Book v1.3 II-11 §33, W-14).
/// </summary>
public readonly record struct CatalogStatisticsKey(
    string FileIdentity,
    uint TableDefPage,
    long SchemaGeneration)
{
    public StatisticsIncarnationKey ToIncarnationKey() =>
        new(FileIdentity, TableDefPage, SchemaGeneration);

    public static CatalogStatisticsKey FromIncarnationKey(StatisticsIncarnationKey key) =>
        new(key.FileIdentity, (uint)key.TableIncarnation, key.PopulationGeneration);
}

/// <summary>
/// Zero-mutation advisory statistics for a single physical B-tree index (II-11 §33, W-14).
/// </summary>
public sealed record IndexStatistics(
    int PhysicalIndexNumber,
    string LogicalName,
    bool IsPrimaryKey,
    bool IsUnique,
    bool IgnoreNulls,
    bool Required,
    ImmutableArray<int> ColumnPhysicalNumbers,
    ImmutableArray<bool> ColumnAscending,
    long UniqueEntryCount,
    long EntryCount,
    double EstimatedNdv,
    int EstimatedBTreeHeight,
    double EstimatedLeafPages,
    bool IsAllColumnsLosslessCovering)
{
    /// <summary>
    /// True only when this index covers every row of the table including rows with <c>NULL</c> keys.
    /// An <c>IgnoreNulls</c> index omits <c>NULL</c>-key rows and must NEVER be walked for full-table enumeration
    /// or nullable predicates (Book v1.3 II-11 §3.1, T-SQL-15, W-14).
    /// </summary>
    public bool IsCompleteForTableScan => !IgnoreNulls;

    public int LeadingColumnPhysicalNumber =>
        ColumnPhysicalNumbers.IsDefaultOrEmpty ? -1 : ColumnPhysicalNumbers[0];
}

/// <summary>
/// Strictly advisory, zero-mutation table statistics read directly from <see cref="TableDefinition"/>
/// (unifying <see cref="DisposableTableStatistics"/> per II-11 §33, W-14).
/// </summary>
public sealed record TableStatistics(
    CatalogStatisticsKey Key,
    string TableName,
    long RowCount,
    int EstimatedAverageRowBytes,
    double EstimatedDataPages,
    ImmutableArray<IndexStatistics> Indexes)
{
    /// <summary>Always false: estimated distinct counts never prove uniqueness (II-11 §33).</summary>
    public bool ProvesUniqueness => false;

    /// <summary>Always false: statistics never act as an authoritative scan termination bound (II-11 §33).</summary>
    public bool IsAuthoritativeScanBound => false;

    /// <summary>Always false: reading statistics never invokes user expressions (II-11 §33).</summary>
    public bool InvokedUserExpressions => false;

    /// <summary>Always false: statistics never mutate file pages or private catalog bytes (II-11 §33).</summary>
    public bool WrotePrivateCatalogBytes => false;

    /// <summary>Converts to <see cref="DisposableTableStatistics"/> for interoperability with <see cref="SqlCostModel"/>.</summary>
    public DisposableTableStatistics ToDisposableTableStatistics()
    {
        long? maxNdv = null;
        if (!Indexes.IsDefaultOrEmpty)
        {
            long best = 0;
            for (int i = 0; i < Indexes.Length; i++)
            {
                if (Indexes[i].UniqueEntryCount > best)
                {
                    best = Indexes[i].UniqueEntryCount;
                }
            }
            if (best > 0)
            {
                maxNdv = best;
            }
        }
        return new DisposableTableStatistics(
            incarnation: Key.ToIncarnationKey(),
            tableName: TableName,
            estimatedRowCount: RowCount,
            estimatedDistinctKeyCount: maxNdv,
            estimatedAverageRowBytes: EstimatedAverageRowBytes,
            sampledNativePages: Math.Max(1, (int)Math.Ceiling(EstimatedDataPages)));
    }

    public IndexStatistics? FindBestIndexForLeadingColumn(int physicalColumnNumber)
    {
        if (Indexes.IsDefaultOrEmpty)
        {
            return null;
        }
        IndexStatistics? best = null;
        for (int i = 0; i < Indexes.Length; i++)
        {
            IndexStatistics idx = Indexes[i];
            if (idx.LeadingColumnPhysicalNumber != physicalColumnNumber)
            {
                continue;
            }
            if (best is null
                || (idx.IsPrimaryKey && !best.IsPrimaryKey)
                || (idx.IsUnique && !best.IsUnique && !best.IsPrimaryKey)
                || (idx.EstimatedNdv > best.EstimatedNdv && idx.IsPrimaryKey == best.IsPrimaryKey && idx.IsUnique == best.IsUnique))
            {
                best = idx;
            }
        }
        return best;
    }
}

/// <summary>
/// Zero-mutation, advisory-only catalog statistics reader and selectivity/cardinality estimator (Book v1.3 II-11 §33, W-14).
/// Reads existing <see cref="TableDefinition.RowCount"/>, per-index <see cref="PhysicalIndex.UniqueEntryCount"/>,
/// and estimates B-tree heights, leaf pages, average row widths, predicate selectivities, and join cardinalities
/// with zero on-disk mutation and zero user-expression evaluation.
/// </summary>
public sealed class CatalogStatisticsProvider
{
    private const double UsablePageBytes = 3800.0;
    private const double UsableIndexLeafBytes = 3500.0;
    private const double AverageVariableColumnBytes = 24.0;
    private const int MinEstimatedRowBytes = 16;

    private readonly ConcurrentDictionary<CatalogStatisticsKey, TableStatistics> _cache = new();
    private readonly string _defaultFileIdentity;
    private long _schemaGeneration;

    public CatalogStatisticsProvider(string fileIdentity = "default", long initialSchemaGeneration = 1)
    {
        _defaultFileIdentity = string.IsNullOrEmpty(fileIdentity) ? "default" : fileIdentity;
        _schemaGeneration = initialSchemaGeneration;
    }

    public long SchemaGeneration => Volatile.Read(ref _schemaGeneration);

    /// <summary>Bumps the schema generation and clears stale cached entries on DDL/schema change.</summary>
    public long InvalidateSchema()
    {
        long next = Interlocked.Increment(ref _schemaGeneration);
        _cache.Clear();
        return next;
    }

    public void Clear() => _cache.Clear();

    public int CachedEntryCount => _cache.Count;

    /// <summary>
    /// Returns strictly advisory, zero-mutation statistics for <paramref name="table"/> keyed by
    /// <c>(FileIdentity, TableDefPage, SchemaGeneration)</c>.
    /// </summary>
    public TableStatistics GetTableStatistics(
        string tableName,
        TableDefinition table,
        string? fileIdentity = null,
        long? schemaGeneration = null,
        DisposableTableStatistics? overrideStats = null)
    {
        ArgumentNullException.ThrowIfNull(table);
        string fid = string.IsNullOrEmpty(fileIdentity) ? _defaultFileIdentity : fileIdentity;
        long gen = schemaGeneration ?? SchemaGeneration;
        var key = new CatalogStatisticsKey(fid, table.FirstPage, gen);

        if (overrideStats is not null && overrideStats.IsValidFor(key.ToIncarnationKey()))
        {
            return ComputeTableStatistics(key, tableName, table, overrideStats);
        }

        return _cache.GetOrAdd(key, k => ComputeTableStatistics(k, tableName, table, overrideStats: null));
    }

    /// <summary>
    /// Returns whether a column's native B-tree index key representation is provably lossless so its exact
    /// scalar value can be reconstructed from an index entry without reading the base data page (II-11 §3.1, W-14).
    /// Jet Text and Memo index keys fold case/accents/trailing spaces and truncate at 510 bytes, so they are NEVER lossless!
    /// </summary>
    public static bool IsLosslessCoveringColumn(ColumnDescriptor column)
    {
        if (column.CalculatedResultType is not null)
        {
            return false;
        }
        return column.TypeCode switch
        {
            NativeTypes.Boolean => true,
            NativeTypes.Byte => true,
            NativeTypes.Integer => true,
            NativeTypes.Long => true,
            NativeTypes.BigInt => true,
            NativeTypes.Currency => true,
            NativeTypes.Single => true,
            NativeTypes.Double => true,
            NativeTypes.DateTime => true,
            NativeTypes.Guid => true,
            // Text, Memo, Binary, Ole, Numeric (17B), Complex, ExtendedDateTime: NEVER treated as lossless covering keys.
            _ => false,
        };
    }

    /// <summary>
    /// Returns whether every column of <paramref name="index"/> is losslessly recoverable from its index entry.
    /// </summary>
    public static bool IsLosslessCoveringIndex(TableDefinition table, PhysicalIndex index)
    {
        if (index.Columns.Count == 0)
        {
            return false;
        }
        for (int i = 0; i < index.Columns.Count; i++)
        {
            int physNum = index.Columns[i].PhysicalNumber;
            ColumnDescriptor? col = FindColumnByPhysicalNumber(table, physNum);
            if (col is null || !IsLosslessCoveringColumn(col))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Estimates average stored row width in bytes purely from <see cref="TableDefinition.Columns"/>.</summary>
    public static int EstimateAverageRowBytes(TableDefinition table)
    {
        double total = 12.0; // Row header + null bitmap overhead
        for (int i = 0; i < table.Columns.Count; i++)
        {
            ColumnDescriptor col = table.Columns[i];
            if (NativeTypes.FixedWidth(col.TypeCode) is int fw)
            {
                total += fw;
            }
            else if (col.TypeCode == NativeTypes.Boolean)
            {
                total += 1.0;
            }
            else if (col.TypeCode == NativeTypes.BigInt)
            {
                total += 8.0;
            }
            else if (col.TypeCode == NativeTypes.ExtendedDateTime)
            {
                total += 42.0;
            }
            else if (col.TypeCode == NativeTypes.Text)
            {
                total += Math.Min(col.Length > 0 ? col.Length * 0.5 : AverageVariableColumnBytes, 64.0);
            }
            else
            {
                total += AverageVariableColumnBytes;
            }
        }
        return Math.Max(MinEstimatedRowBytes, (int)Math.Ceiling(total));
    }

    /// <summary>
    /// Estimates selectivity in <c>[0.0, 1.0]</c> for a list of CNF predicates against table statistics.
    /// </summary>
    public double EstimatePredicatesSelectivity(
        IReadOnlyList<LogicalPredicate> predicates,
        IReadOnlyList<SourceSlot> sources,
        Func<int, TableStatistics?>? tableStatsLookup = null)
    {
        if (predicates.Count == 0)
        {
            return 1.0;
        }
        double combined = 1.0;
        for (int i = 0; i < predicates.Count; i++)
        {
            LogicalPredicate pred = predicates[i];
            if (pred.IsAlwaysFalse)
            {
                return 0.0;
            }
            if (pred.IsAlwaysTrue)
            {
                continue;
            }
            double sel = EstimateSyntaxSelectivity(pred.Syntax, sources, tableStatsLookup);
            combined *= Math.Clamp(sel, 0.0, 1.0);
        }
        return Math.Clamp(combined, 0.0, 1.0);
    }

    /// <summary>Estimates selectivity in <c>[0.0, 1.0]</c> for a single expression node.</summary>
    public double EstimateSyntaxSelectivity(
        SyntaxNode node,
        IReadOnlyList<SourceSlot> sources,
        Func<int, TableStatistics?>? tableStatsLookup = null)
    {
        switch (node.Kind)
        {
            case SyntaxKind.Literal:
                return node.Literal switch
                {
                    LiteralKind.Boolean => node.Value.Int64 != 0 ? 1.0 : 0.0,
                    LiteralKind.Null => 0.0,
                    _ => 0.5,
                };

            case SyntaxKind.Unary when node.Operation == ScalarOperation.Not && node.Left is not null:
                return Math.Clamp(1.0 - EstimateSyntaxSelectivity(node.Left, sources, tableStatsLookup), 0.01, 0.99);

            case SyntaxKind.Binary when node.Operation == ScalarOperation.And && node.Left is not null && node.Right is not null:
                return Math.Clamp(
                    EstimateSyntaxSelectivity(node.Left, sources, tableStatsLookup)
                    * EstimateSyntaxSelectivity(node.Right, sources, tableStatsLookup),
                    0.0,
                    1.0);

            case SyntaxKind.Binary when node.Operation == ScalarOperation.Or && node.Left is not null && node.Right is not null:
            {
                double s1 = EstimateSyntaxSelectivity(node.Left, sources, tableStatsLookup);
                double s2 = EstimateSyntaxSelectivity(node.Right, sources, tableStatsLookup);
                return Math.Clamp(s1 + s2 - (s1 * s2), 0.0, 1.0);
            }

            case SyntaxKind.Binary when node.Left is not null && node.Right is not null:
                return EstimateComparisonSelectivity(node.Operation, node.Left, node.Right, sources, tableStatsLookup);

            case SyntaxKind.IsNull when node.Left is not null:
            {
                double isNullSel = EstimateNullFraction(node.Left, sources, tableStatsLookup);
                return node.Negated ? 1.0 - isNullSel : isNullSel;
            }

            case SyntaxKind.Between when node.Left is not null:
            {
                double betweenSel = 0.25;
                return node.Negated ? 1.0 - betweenSel : betweenSel;
            }

            case SyntaxKind.In when node.Left is not null:
            {
                int k = Math.Max(1, node.Items.Count);
                double eqSel = EstimateEqualitySelectivityForTarget(node.Left, sources, tableStatsLookup);
                double inSel = Math.Clamp(k * eqSel, 0.0001, 0.95);
                return node.Negated ? 1.0 - inSel : inSel;
            }

            case SyntaxKind.Like when node.Right is not null:
            {
                double likeSel = IsPrefixLikePattern(node.Right) ? 0.15 : 0.50;
                return node.Negated ? 1.0 - likeSel : likeSel;
            }

            case SyntaxKind.Exists:
                return node.Negated ? 0.5 : 0.5;

            case SyntaxKind.InSubquery:
                return node.Negated ? 0.5 : 0.25;

            default:
                return 0.5;
        }
    }

    /// <summary>Estimates output cardinality for a filtered base-table scan.</summary>
    public double EstimateScanCardinality(
        TableStatistics stats,
        IReadOnlyList<LogicalPredicate> predicates,
        IReadOnlyList<SourceSlot> sources)
    {
        if (stats.RowCount == 0)
        {
            return 0.0;
        }
        double sel = EstimatePredicatesSelectivity(predicates, sources, _ => stats);
        if (sel <= 0.0)
        {
            return 0.0;
        }
        return Math.Max(1.0, stats.RowCount * sel);
    }

    /// <summary>Estimates output cardinality for a relational join.</summary>
    public double EstimateJoinCardinality(
        LogicalJoinKind kind,
        double leftRows,
        double rightRows,
        double? leftKeyNdv = null,
        double? rightKeyNdv = null,
        bool hasEquiKey = true)
    {
        leftRows = Math.Max(0.0, leftRows);
        rightRows = Math.Max(0.0, rightRows);
        double maxLeft = Math.Max(1.0, leftRows);
        double maxRight = Math.Max(1.0, rightRows);

        switch (kind)
        {
            case LogicalJoinKind.Cross:
                return leftRows * rightRows;

            case LogicalJoinKind.Semi:
            {
                if (leftRows == 0.0 || rightRows == 0.0)
                {
                    return 0.0;
                }
                double lNdv = leftKeyNdv is > 0 ? Math.Clamp(leftKeyNdv.Value, 1.0, maxLeft) : maxLeft;
                double rNdv = rightKeyNdv is > 0 ? Math.Clamp(rightKeyNdv.Value, 1.0, maxRight) : maxRight;
                double matchFrac = hasEquiKey ? Math.Clamp(rNdv / lNdv, 0.05, 1.0) : 0.5;
                return Math.Max(1.0, leftRows * matchFrac);
            }

            case LogicalJoinKind.Anti:
            {
                if (leftRows == 0.0)
                {
                    return 0.0;
                }
                if (rightRows == 0.0)
                {
                    return leftRows;
                }
                double semi = EstimateJoinCardinality(LogicalJoinKind.Semi, leftRows, rightRows, leftKeyNdv, rightKeyNdv, hasEquiKey);
                return Math.Max(0.0, leftRows - semi);
            }

            default:
            {
                double innerEst;
                if (leftRows == 0.0 || rightRows == 0.0)
                {
                    innerEst = 0.0;
                }
                else if (hasEquiKey)
                {
                    double lNdv = leftKeyNdv is > 0
                        ? Math.Clamp(leftKeyNdv.Value, 1.0, maxLeft)
                        : Math.Max(1.0, leftRows * 0.5);
                    double rNdv = rightKeyNdv is > 0
                        ? Math.Clamp(rightKeyNdv.Value, 1.0, maxRight)
                        : Math.Max(1.0, rightRows * 0.5);
                    double maxNdv = Math.Max(lNdv, rNdv);
                    innerEst = Math.Max(1.0, (leftRows * rightRows) / maxNdv);
                }
                else
                {
                    innerEst = Math.Max(1.0, leftRows * rightRows * 0.1);
                }

                return kind switch
                {
                    LogicalJoinKind.Left => Math.Max(leftRows, innerEst),
                    LogicalJoinKind.Right => Math.Max(rightRows, innerEst),
                    _ => innerEst,
                };
            }
        }
    }

    /// <summary>
    /// Estimates output group count for an explicit <c>GROUP BY</c> using leading-column
    /// <see cref="IndexStatistics.EstimatedNdv"/> when available (&gt; 0), safely clamped to <c>[1, inputRows]</c>,
    /// falling back to <c>Sqrt(inputRows)</c> when no leading index NDV is known (W-14 C-2).
    /// </summary>
    public double EstimateGroupByCardinality(
        double inputRows,
        IReadOnlyList<ExpressionProgram> groupKeys,
        IReadOnlyList<SourceSlot> sources)
    {
        double clampedInput = Math.Max(1.0, inputRows);
        if (groupKeys.Count == 0)
        {
            return 1.0;
        }

        double? estimatedNdv = null;
        for (int i = 0; i < groupKeys.Count; i++)
        {
            if (groupKeys[i].BareField is not { } bf)
            {
                continue;
            }
            if ((uint)bf.Source >= (uint)sources.Count || sources[bf.Source].Subquery is not null)
            {
                continue;
            }
            SourceSlot slot = sources[bf.Source];
            TableStatistics ts = GetTableStatistics(slot.TableName, slot.Table);
            IndexStatistics? idx = ts.FindBestIndexForLeadingColumn(bf.Column.PhysicalNumber);
            if (idx is not null && idx.EstimatedNdv > 0)
            {
                estimatedNdv = estimatedNdv is null
                    ? idx.EstimatedNdv
                    : Math.Min(clampedInput, estimatedNdv.Value * idx.EstimatedNdv);
            }
        }

        if (estimatedNdv is > 0)
        {
            return Math.Clamp(estimatedNdv.Value, 1.0, clampedInput);
        }

        return Math.Clamp(Math.Sqrt(clampedInput), 1.0, clampedInput);
    }

    private static TableStatistics ComputeTableStatistics(
        CatalogStatisticsKey key,
        string tableName,
        TableDefinition table,
        DisposableTableStatistics? overrideStats)
    {
        long rowCount = overrideStats is not null ? overrideStats.EstimatedRowCount : table.RowCount;
        int avgRowBytes = overrideStats is not null && overrideStats.EstimatedAverageRowBytes > 0
            ? overrideStats.EstimatedAverageRowBytes
            : EstimateAverageRowBytes(table);
        double dataPages = overrideStats is not null && overrideStats.SampledNativePages > 0
            ? overrideStats.SampledNativePages
            : Math.Max(1.0, Math.Ceiling((Math.Max(1L, rowCount) * avgRowBytes) / UsablePageBytes));

        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        var logicalByPhys = new Dictionary<int, LogicalIndex>();
        for (int i = 0; i < table.LogicalIndexes.Count; i++)
        {
            LogicalIndex li = table.LogicalIndexes[i];
            if (!logicalByPhys.ContainsKey(li.PhysicalNumber) || li.IndexType == idxRules.PrimaryKeyType)
            {
                logicalByPhys[li.PhysicalNumber] = li;
            }
        }

        var indexes = ImmutableArray.CreateBuilder<IndexStatistics>(table.PhysicalIndexes.Count);
        for (int i = 0; i < table.PhysicalIndexes.Count; i++)
        {
            PhysicalIndex pi = table.PhysicalIndexes[i];
            logicalByPhys.TryGetValue(pi.Number, out LogicalIndex? li);
            bool isPk = li is not null && li.IndexType == idxRules.PrimaryKeyType;
            bool isUnique = isPk || pi.Unique(idxRules);
            bool ignoreNulls = pi.IgnoreNulls(idxRules);
            bool required = isPk || pi.Required(idxRules);

            var colNums = ImmutableArray.CreateBuilder<int>(pi.Columns.Count);
            var colAsc = ImmutableArray.CreateBuilder<bool>(pi.Columns.Count);
            double keyBytes = 8.0; // locator + header overhead
            for (int c = 0; c < pi.Columns.Count; c++)
            {
                IndexColumn ic = pi.Columns[c];
                colNums.Add(ic.PhysicalNumber);
                colAsc.Add(ic.Ascending);
                ColumnDescriptor? cd = FindColumnByPhysicalNumber(table, ic.PhysicalNumber);
                keyBytes += cd is not null && NativeTypes.FixedWidth(cd.TypeCode) is int fw ? fw : 16.0;
            }

            long uniqueEntries = pi.UniqueEntryCount;
            double ndv = isUnique
                ? Math.Max(1.0, rowCount)
                : uniqueEntries > 0
                    ? Math.Min(Math.Max(1.0, rowCount), uniqueEntries)
                    : Math.Max(1.0, Math.Sqrt(Math.Max(1.0, rowCount)));

            double leafPages = Math.Max(1.0, Math.Ceiling((Math.Max(1L, rowCount) * keyBytes) / UsableIndexLeafBytes));
            double fanout = Math.Max(4.0, UsableIndexLeafBytes / Math.Max(12.0, keyBytes + 4.0));
            int height = leafPages <= 1.0 ? 1 : 1 + (int)Math.Ceiling(Math.Log(leafPages) / Math.Log(fanout));

            indexes.Add(new IndexStatistics(
                PhysicalIndexNumber: pi.Number,
                LogicalName: li?.Name ?? $"Idx#{pi.Number}",
                IsPrimaryKey: isPk,
                IsUnique: isUnique,
                IgnoreNulls: ignoreNulls,
                Required: required,
                ColumnPhysicalNumbers: colNums.ToImmutable(),
                ColumnAscending: colAsc.ToImmutable(),
                UniqueEntryCount: uniqueEntries,
                EntryCount: pi.EntryCount,
                EstimatedNdv: ndv,
                EstimatedBTreeHeight: Math.Max(1, height),
                EstimatedLeafPages: leafPages,
                IsAllColumnsLosslessCovering: IsLosslessCoveringIndex(table, pi)));
        }

        return new TableStatistics(
            Key: key,
            TableName: tableName,
            RowCount: rowCount,
            EstimatedAverageRowBytes: avgRowBytes,
            EstimatedDataPages: dataPages,
            Indexes: indexes.ToImmutable());
    }

    private double EstimateComparisonSelectivity(
        ScalarOperation op,
        SyntaxNode left,
        SyntaxNode right,
        IReadOnlyList<SourceSlot> sources,
        Func<int, TableStatistics?>? tableStatsLookup)
    {
        if (left.Kind == SyntaxKind.Literal && left.Literal == LiteralKind.Null
            || right.Kind == SyntaxKind.Literal && right.Literal == LiteralKind.Null)
        {
            return 0.0; // SQL 3VL: any comparison with literal NULL yields NULL (0 rows).
        }

        switch (op)
        {
            case ScalarOperation.Equal:
            {
                double eq = EstimateEqualitySelectivityForTarget(left, sources, tableStatsLookup);
                if (eq == 0.1)
                {
                    eq = EstimateEqualitySelectivityForTarget(right, sources, tableStatsLookup);
                }
                return eq;
            }

            case ScalarOperation.NotEqual:
            {
                double eq = EstimateComparisonSelectivity(ScalarOperation.Equal, left, right, sources, tableStatsLookup);
                return Math.Clamp(1.0 - eq, 0.05, 0.99);
            }

            case ScalarOperation.Less:
            case ScalarOperation.LessOrEqual:
            case ScalarOperation.Greater:
            case ScalarOperation.GreaterOrEqual:
                return 0.33;

            default:
                return 0.5;
        }
    }

    private double EstimateEqualitySelectivityForTarget(
        SyntaxNode target,
        IReadOnlyList<SourceSlot> sources,
        Func<int, TableStatistics?>? tableStatsLookup)
    {
        if (target.Kind != SyntaxKind.Name || string.IsNullOrEmpty(target.Text))
        {
            return 0.1;
        }
        if (!NullSafety.TryResolveColumn(target.Text, sources, out int slotIndex, out ColumnDescriptor? col, out _)
            || col is null)
        {
            return 0.1;
        }
        if (col.TypeCode == NativeTypes.Boolean)
        {
            return 0.5;
        }
        TableStatistics? stats = tableStatsLookup?.Invoke(slotIndex);
        if (stats is null && slotIndex >= 0 && slotIndex < sources.Count && sources[slotIndex].Table is { } tbl)
        {
            stats = GetTableStatistics(sources[slotIndex].TableName, tbl);
        }
        if (stats is null)
        {
            return 0.1;
        }
        IndexStatistics? idx = stats.FindBestIndexForLeadingColumn(col.PhysicalNumber);
        if (idx is not null && idx.EstimatedNdv > 0.0)
        {
            return Math.Clamp(1.0 / idx.EstimatedNdv, 1e-6, 1.0);
        }
        if (stats.RowCount > 0)
        {
            return Math.Clamp(1.0 / Math.Max(10.0, Math.Sqrt(stats.RowCount)), 1e-6, 1.0);
        }
        return 0.1;
    }

    private double EstimateNullFraction(
        SyntaxNode target,
        IReadOnlyList<SourceSlot> sources,
        Func<int, TableStatistics?>? tableStatsLookup)
    {
        if (target.Kind == SyntaxKind.Name && !string.IsNullOrEmpty(target.Text)
            && NullSafety.TryResolveColumn(target.Text, sources, out int slotIndex, out ColumnDescriptor? col, out _)
            && col is not null)
        {
            TableStatistics? stats = tableStatsLookup?.Invoke(slotIndex);
            if (stats is null && slotIndex >= 0 && slotIndex < sources.Count && sources[slotIndex].Table is { } tbl)
            {
                stats = GetTableStatistics(sources[slotIndex].TableName, tbl);
            }
            if (stats is not null)
            {
                IndexStatistics? idx = stats.FindBestIndexForLeadingColumn(col.PhysicalNumber);
                if (idx is { IsPrimaryKey: true } or { Required: true })
                {
                    return 0.0;
                }
            }
        }
        return 0.05;
    }

    private static bool IsPrefixLikePattern(SyntaxNode patternNode)
    {
        if (patternNode.Kind != SyntaxKind.Literal || patternNode.Literal != LiteralKind.Text || string.IsNullOrEmpty(patternNode.Text))
        {
            return false;
        }
        char first = patternNode.Text[0];
        return first is not ('*' or '?' or '#' or '[' or '%' or '_');
    }

    internal static ColumnDescriptor? FindColumnByPhysicalNumber(TableDefinition table, int physicalNumber)
    {
        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (table.Columns[i].PhysicalNumber == physicalNumber)
            {
                return table.Columns[i];
            }
        }
        return null;
    }
}
