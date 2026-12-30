using System.Collections.Immutable;
using System.Runtime.InteropServices;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Sql.Execution;
using CalcDb.Sql.Specialization;
using CalcDb.Sql.Spill;
using CalcDb.Values;

namespace CalcDb.Sql.Planning;

/// <summary>Result of pulling one row from an <see cref="IPhysicalOperator"/> (Book v1.3 II-11 §4).</summary>
public enum PullStatus : byte
{
    Row = 0,
    End = 1,
    Failure = 2,
}

/// <summary>Ordering guarantee delivered by a physical operator (II-11 §§3.1, 33–34, W-14 Phase 2).</summary>
public enum PhysicalOrderKind : byte
{
    Unordered = 0,
    StorageOrder = 1,
    IndexOrder = 2,
    ExplicitKeys = 3,
}

/// <summary>
/// Physical ordering delivered by a physical plan node, used by <see cref="AccessPathSelector"/> to prove
/// when a trailing <c>Sort</c> can be eliminated safely (<c>SortElimination</c>, Figure F-116 Rule 2).
/// </summary>
public sealed record PhysicalOrderProperty(
    PhysicalOrderKind Kind,
    int? PhysicalIndexNumber = null,
    bool Reversed = false,
    ImmutableArray<OrderKeyRequirement> Keys = default)
{
    public static readonly PhysicalOrderProperty Unordered = new(PhysicalOrderKind.Unordered, Keys: ImmutableArray<OrderKeyRequirement>.Empty);
    public static readonly PhysicalOrderProperty Storage = new(PhysicalOrderKind.StorageOrder, Keys: ImmutableArray<OrderKeyRequirement>.Empty);

    public static PhysicalOrderProperty FromIndex(int physicalIndexNumber, bool reversed, ImmutableArray<OrderKeyRequirement> keys) =>
        new(PhysicalOrderKind.IndexOrder, physicalIndexNumber, reversed, keys.IsDefault ? ImmutableArray<OrderKeyRequirement>.Empty : keys);

    public static PhysicalOrderProperty FromKeys(ImmutableArray<OrderKeyRequirement> keys) =>
        new(PhysicalOrderKind.ExplicitKeys, Keys: keys.IsDefault ? ImmutableArray<OrderKeyRequirement>.Empty : keys);

    /// <summary>
    /// Proves whether this physical output order satisfies <paramref name="requirement"/> without an extra sort.
    /// </summary>
    public bool Satisfies(OrderRequirement requirement)
    {
        switch (requirement.Kind)
        {
            case OrderRequirementKind.AnyOrder:
                return !requirement.HasOrderSensitiveAggregate || Kind == PhysicalOrderKind.StorageOrder;

            case OrderRequirementKind.ExactStorageOrder:
                return Kind == PhysicalOrderKind.StorageOrder;

            case OrderRequirementKind.ExactIndexOrder:
                return Kind == PhysicalOrderKind.IndexOrder
                    && !Reversed
                    && PhysicalIndexNumber == requirement.RequiredPhysicalIndexNumber;

            case OrderRequirementKind.ExplicitOrderBy:
            {
                if (requirement.OrderKeys.IsDefaultOrEmpty)
                {
                    return true;
                }
                if (Keys.IsDefaultOrEmpty || Keys.Length < requirement.OrderKeys.Length)
                {
                    return false;
                }
                for (int i = 0; i < requirement.OrderKeys.Length; i++)
                {
                    OrderKeyRequirement req = requirement.OrderKeys[i];
                    OrderKeyRequirement del = Keys[i];
                    if (req.Descending != del.Descending)
                    {
                        return false;
                    }
                    bool eitherHasColumn = (req.SourceSlot >= 0 && req.ColumnPhysicalNumber >= 0)
                        || (del.SourceSlot >= 0 && del.ColumnPhysicalNumber >= 0);
                    if (Kind == PhysicalOrderKind.IndexOrder || eitherHasColumn)
                    {
                        if (req.SourceSlot < 0 || req.ColumnPhysicalNumber < 0
                            || del.SourceSlot != req.SourceSlot
                            || del.ColumnPhysicalNumber != req.ColumnPhysicalNumber)
                        {
                            return false;
                        }
                        continue;
                    }
                    if (!string.Equals(req.ExpressionText, del.ExpressionText, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }
                return true;
            }

            default:
                return false;
        }
    }

    public string Describe() => Kind switch
    {
        PhysicalOrderKind.Unordered => "Unordered",
        PhysicalOrderKind.StorageOrder => "StorageOrder",
        PhysicalOrderKind.IndexOrder => $"IndexOrder(idx#{PhysicalIndexNumber}{(Reversed ? " REV" : "")})",
        PhysicalOrderKind.ExplicitKeys => $"ExplicitKeys({string.Join(", ", (Keys.IsDefault ? ImmutableArray<OrderKeyRequirement>.Empty : Keys).Select(static k => k.Descending ? $"{k.ExpressionText} DESC" : k.ExpressionText))})",
        _ => Kind.ToString(),
    };
}

/// <summary>
/// One row yielded by a scalar pull <see cref="IPhysicalOperator"/> (II-11 §4, W-14).
/// Carries base-table <see cref="RowId"/> provenance, optional multi-table joined tuple, optional materialized
/// values (for covering scans / index-only extrema / projections), and monotonic <see cref="OrderToken"/>.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public struct PhysicalRow
{
    public RowId PrimaryRowId;
    public RowId?[]? TupleRowIds;
    public NativeVariant[]? MaterializedValues;
    public ColumnSemanticFlags[]? MaterializedFlags;
    public long OrderToken;

    public readonly bool HasMaterializedValues => MaterializedValues is not null;

    public readonly bool HasMaterializedFlags => MaterializedFlags is not null;

    public static PhysicalRow FromRowId(RowId rowId, long orderToken) =>
        new() { PrimaryRowId = rowId, OrderToken = orderToken };

    public static PhysicalRow FromValues(
        NativeVariant[] values,
        long orderToken,
        RowId primaryRowId = default,
        ColumnSemanticFlags[]? flags = null) =>
        new()
        {
            PrimaryRowId = primaryRowId,
            MaterializedValues = values,
            MaterializedFlags = flags,
            OrderToken = orderToken,
        };

    public static PhysicalRow FromTuple(RowId?[]? tuple, long orderToken, bool requiresBaseRowIds = true) =>
        new()
        {
            TupleRowIds = requiresBaseRowIds ? tuple : null,
            OrderToken = orderToken,
        };
}

/// <summary>
/// Per-execution context shared across all operators in one running physical plan (II-11 §§4, 21, 32).
/// Plumbs <see cref="PlanExecutionTracker"/>, <see cref="SqlExecutionBudget"/>, <see cref="ISqlTempStore"/>,
/// and <see cref="CancellationToken"/> without global mutable state.
/// </summary>
public sealed class PhysicalExecutionContext
{
    public PhysicalExecutionContext(
        ISqlDatabase database,
        BoundSelect boundSelect,
        ResultKind cursorKind = ResultKind.Snapshot,
        NativeVariant[]? parameters = null,
        SqlExecutionOptions? executionOptions = null,
        PlanExecutionTracker? tracker = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(boundSelect);
        Database = database;
        BoundSelect = boundSelect;
        CursorKind = cursorKind;
        Parameters = parameters ?? [];
        ExecutionOptions = executionOptions;
        Budget = executionOptions?.Budget ?? new SqlExecutionBudget(long.MaxValue / 4);
        TempStore = executionOptions?.TempStore;
        Tracker = tracker ?? executionOptions?.PlanTracker;
        CancellationToken = cancellationToken;
    }

    public ISqlDatabase Database { get; }
    public BoundSelect BoundSelect { get; }
    public ResultKind CursorKind { get; }
    public NativeVariant[] Parameters { get; }
    public NativeVariant[] OuterValues { get; init; } = [];
    public SqlExecutionOptions? ExecutionOptions { get; }
    public SqlExecutionBudget Budget { get; }
    public ISqlTempStore? TempStore { get; }
    public PlanExecutionTracker? Tracker { get; }
    public CancellationToken CancellationToken { get; }
    public bool QueryTextRoundTrip { get; init; } = true;
    public bool SkipDeletedRows { get; init; }
    public bool IsSubquery { get; init; }

    public void MarkOperatorExecuted(int operatorId) => Tracker?.MarkOperatorExecuted(operatorId);

    public PlanOperatorExecutionCounters? TryCounters(int operatorId)
    {
        if (Tracker is null)
        {
            return null;
        }
        try
        {
            return Tracker.CountersFor(operatorId);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}

/// <summary>
/// Unified portable scalar/batched pull operator interface (Book v1.3 I-11, II-11 §4, Master Plan §5.3, W-14).
/// </summary>
public interface IPhysicalOperator : IDisposable
{
    PhysicalPlanNode Metadata { get; }

    bool Open(PhysicalExecutionContext context, out SqlFailure? failure);

    PullStatus PullNext(PhysicalExecutionContext context, out PhysicalRow row, out SqlFailure? failure);

    /// <summary>
    /// Pulls up to <see cref="RowBatch.Capacity"/> rows into <paramref name="batch"/> for blocking or exhaust pipeline
    /// segments. Incremental <see cref="OccurrenceStore{T}"/> cursors MUST call scalar <see cref="PullNext"/> to
    /// preserve lazy-chunk error timing (Book II-11 §4, <c>T-SQL-19</c>).
    /// </summary>
    PullStatus PullBatch(PhysicalExecutionContext context, ref RowBatch batch, out SqlFailure? failure)
    {
        batch.Clear();
        failure = null;
        int capacity = batch.Capacity;
        for (int i = 0; i < capacity; i++)
        {
            PullStatus status = PullNext(context, out PhysicalRow row, out failure);
            if (status == PullStatus.Failure)
            {
                batch.Clear();
                return PullStatus.Failure;
            }
            if (status == PullStatus.End)
            {
                return batch.Count > 0 ? PullStatus.Row : PullStatus.End;
            }
            batch.AppendRow(ref row);
        }
        return PullStatus.Row;
    }
}
