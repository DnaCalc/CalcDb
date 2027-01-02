using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Execution;

/// <summary>
/// Live Family 3 <see cref="IPhysicalOperator"/> executing a derived-table <see cref="BoundSelect"/>
/// (<c>FROM (SELECT ...) AS D</c>, both single-source and joined derived tables; Book v1.3 II-11 §§4, 33,
/// Master Plan §5.3, Wave R7).
/// <para>
/// Preserves <c>derivedRowLimit</c> (early stop for <c>TOP N</c> over <c>UNION ALL</c> per
/// <c>evidence/r-par-1/err-union-bad-late-arm</c> <c>f656b5c036.a1</c> call 93), <c>elideInnerOrder</c>,
/// <c>skipDeletedRows</c> (ACE 3167), and <c>trackUnordered</c>, while exposing <see cref="MaterializedRows"/>
/// and <see cref="RowCount"/> for runtime smaller-side build selection and <see cref="IndexedNestedLoopJoinOp"/>
/// outer streaming.
/// </para>
/// </summary>
public sealed class DerivedScopeOp : IPhysicalOperator, IKnownRowCountOperator
{
    private readonly BoundSelect _innerSelect;
    private readonly int _sourceSlot;
    private readonly bool[]? _referencedColumns;
    private readonly bool _elideInnerOrder;
    private readonly int? _derivedRowLimit;
    private readonly bool _skipDeletedRows;
    private readonly bool _trackUnordered;
    private readonly bool _materializeAllAtOpen;
    private readonly IReadOnlyList<NativeVariant?>? _explicitParameters;
    private readonly bool _emitTupleRowIds;
    private readonly int _totalSources;
    private readonly bool _propagateUnionRowFailures;

    private SelectCursor? _childCursor;
    private List<NativeVariant[]>? _materializedRows;
    private List<RowId?>? _materializedBaseRowIds;
    private bool _ownsMaterializedRows;
    private bool _anyReferenced;
    private int _width;
    private int _pos;
    private long _streamIndex;
    private bool _childUnordered;
    private bool _lastRowUnordered;
    private RowId _lastRowBaseRowId;
    private SqlFailure? _lastRowUnionMoveFailure;
    private UnionRowFailureDetail? _lastRowUnionFailureDetail;
    private bool _eof;
    private bool _disposed;

    public DerivedScopeOp(
        PhysicalPlanNode metadata,
        BoundSelect innerSelect,
        int sourceSlot = 0,
        bool[]? referencedColumns = null,
        bool elideInnerOrder = false,
        int? derivedRowLimit = null,
        bool skipDeletedRows = false,
        bool trackUnordered = true,
        bool materializeAllAtOpen = true,
        IReadOnlyList<NativeVariant?>? explicitParameters = null,
        bool emitTupleRowIds = false,
        int totalSources = 1,
        bool propagateUnionRowFailures = false)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(innerSelect);
        Metadata = metadata;
        _innerSelect = innerSelect;
        _sourceSlot = sourceSlot;
        _referencedColumns = referencedColumns;
        _elideInnerOrder = elideInnerOrder;
        _derivedRowLimit = derivedRowLimit;
        _skipDeletedRows = skipDeletedRows;
        _trackUnordered = trackUnordered;
        _materializeAllAtOpen = materializeAllAtOpen;
        _explicitParameters = explicitParameters;
        _emitTupleRowIds = emitTupleRowIds;
        _totalSources = Math.Max(1, totalSources);
        _propagateUnionRowFailures = propagateUnionRowFailures;
    }

    internal SqlFailure? LastRowUnionMoveFailure => _lastRowUnionMoveFailure;

    internal UnionRowFailureDetail? LastRowUnionFailureDetail => _lastRowUnionFailureDetail;

    public PhysicalPlanNode Metadata { get; }

    public int SourceSlot => _sourceSlot;

    /// <summary>Materialized derived rows when opened with <c>materializeAllAtOpen = true</c> (or after streaming).</summary>
    public IReadOnlyList<NativeVariant[]>? MaterializedRows => _materializedRows;

    /// <summary>Actual materialized row count when <see cref="MaterializedRows"/> is populated; otherwise -1.</summary>
    public int RowCount => _materializedRows?.Count ?? -1;

    /// <summary>True when all emitted rows from the inner derived query have identified order.</summary>
    public bool IsOrdered => !_childUnordered;

    /// <summary>Whether the most recently pulled row came from an unordered inner run.</summary>
    public bool LastRowUnordered => _lastRowUnordered;

    /// <summary>Underlying base table <see cref="RowId"/> of the most recently pulled row for single-base-table derived queries.</summary>
    public RowId LastRowBaseRowId => _lastRowBaseRowId;

    /// <summary>Number of columns in each materialized derived row.</summary>
    public int ColumnWidth => _width;

    /// <summary>Whether at least one column in the derived table is referenced by the outer query.</summary>
    public bool AnyReferenced => _anyReferenced;

    public bool TryGetKnownRowCount(out long count)
    {
        if (_materializedRows is not null)
        {
            count = _materializedRows.Count;
            return true;
        }
        count = 0;
        return false;
    }

    /// <summary>
    /// Transfers ownership of the materialized row list (and its owned <see cref="NativeVariant"/> cells) to the caller
    /// so <see cref="Dispose"/> does not double-free them.
    /// </summary>
    internal List<NativeVariant[]>? TakeMaterializedRows()
    {
        _ownsMaterializedRows = false;
        return _materializedRows;
    }

    internal List<RowId?>? TakeMaterializedBaseRowIds() => _materializedBaseRowIds;

    private bool TracksBaseRowIds() =>
        !_innerSelect.Grouped
        && !_innerSelect.IsUnion
        && !_innerSelect.IsCrosstab
        && _innerSelect.Predicate != SelectPredicate.Distinct
        && _innerSelect.Sources.Count == 1
        && _innerSelect.Sources[0].Subquery is null;

    public static RowId EncodeDerivedRowId(long rowIndex) =>
        new((uint)(rowIndex >> 8), (byte)(rowIndex & 0xFF));

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(context);
        failure = null;
        ResetState();

        bool[]? referenced = _referencedColumns;
        _width = referenced is not null ? referenced.Length : _innerSelect.ColumnList.Count;
        _anyReferenced = referenced is null || referenced.Any(static r => r);

        IReadOnlyList<NativeVariant?>? paramList = _explicitParameters ?? CopyParametersAsNullable(context.Parameters);

        SelectCursor? child = SelectCursor.OpenCore(
            _innerSelect,
            context.Database,
            ResultKind.Snapshot,
            paramList,
            referenced,
            out failure,
            executionOptions: context.ExecutionOptions,
            elideOrderBy: _elideInnerOrder,
            isDerivedTable: true,
            derivedRowLimit: _derivedRowLimit,
            skipDeletedRows: _skipDeletedRows || context.SkipDeletedRows,
            trackUnordered: _trackUnordered,
            cancellationToken: context.CancellationToken);
        if (child is null)
        {
            return false;
        }

        context.MarkOperatorExecuted(Metadata.OperatorId);

        if (!_materializeAllAtOpen)
        {
            _childCursor = child;
            _childCursor.MoveFirst();
            return true;
        }

        // Materialize all derived rows upfront so RowCount is known immediately for smaller-side hash build
        // and INLJ outer driving, closing the inner cursor as early as possible.
        var rows = new List<NativeVariant[]>();
        List<RowId?>? baseRowIds = TracksBaseRowIds() ? [] : null;
        bool anyUnordered = false;
        try
        {
            child.MoveFirst();
            int step = 0;
            while (!child.Eof)
            {
                if ((++step & 4095) == 0 && context.CancellationToken.IsCancellationRequested)
                {
                    failure = SqlFailure.Canceled(SqlPhase.Open);
                    ClearOwnedRows(rows);
                    return false;
                }
                if (child.FetchFailure is { } fetch)
                {
                    failure = fetch;
                    ClearOwnedRows(rows);
                    return false;
                }
                RowId? thisBaseRowId = baseRowIds is not null && child.TryStandCurrentRowId(0, out RowId innerRid)
                    ? innerRid
                    : null;
                var rowVals = new NativeVariant[_width];
                bool rowDeleted = false;
                if (_anyReferenced)
                {
                    for (int c = 0; c < _width; c++)
                    {
                        if (referenced is not null && !referenced[c])
                        {
                            continue;
                        }
                        if (!child.Read(c, out NativeVariant v, out SqlFailure? readFail, anyOrder: true, out bool rowUnordered))
                        {
                            for (int clean = 0; clean < c; clean++)
                            {
                                SelectValues.Clear(ref rowVals[clean]);
                            }
                            if ((_skipDeletedRows || context.SkipDeletedRows) && readFail is { IsNotModelled: false, Number: 3167 })
                            {
                                rowDeleted = true;
                                break;
                            }
                            failure = readFail! with { Phase = SqlPhase.Open };
                            ClearOwnedRows(rows);
                            return false;
                        }
                        anyUnordered |= rowUnordered;
                        rowVals[c] = SelectValues.Copy(v);
                    }
                }
                else if (child.HasAmbiguity)
                {
                    anyUnordered = true;
                }
                if (rowDeleted)
                {
                    child.MoveNext();
                    continue;
                }
                rows.Add(rowVals);
                baseRowIds?.Add(thisBaseRowId);
                child.MoveNext();
            }
            if (child.FetchFailure is { } last)
            {
                failure = last;
                ClearOwnedRows(rows);
                return false;
            }
            _materializedRows = rows;
            _materializedBaseRowIds = baseRowIds;
            _ownsMaterializedRows = true;
            _childUnordered = anyUnordered;
            _pos = 0;
            return true;
        }
        finally
        {
            child.Dispose();
        }
    }

    public PullStatus PullNext(PhysicalExecutionContext context, out PhysicalRow row, out SqlFailure? failure)
    {
        failure = null;
        if (_eof)
        {
            row = default;
            return PullStatus.End;
        }
        if (context.CancellationToken.IsCancellationRequested)
        {
            failure = SqlFailure.Canceled(SqlPhase.Open);
            row = default;
            return PullStatus.Failure;
        }

        if (_materializedRows is not null)
        {
            if (_pos >= _materializedRows.Count)
            {
                _eof = true;
                row = default;
                return PullStatus.End;
            }
            int idx = _pos++;
            _lastRowUnordered = _childUnordered;
            RowId rid = EncodeDerivedRowId(idx);
            if (_emitTupleRowIds)
            {
                var tuple = new RowId?[_totalSources];
                tuple[_sourceSlot] = rid;
                row = new PhysicalRow
                {
                    PrimaryRowId = rid,
                    TupleRowIds = tuple,
                    MaterializedValues = _materializedRows[idx],
                    OrderToken = idx,
                };
            }
            else
            {
                row = PhysicalRow.FromValues(_materializedRows[idx], idx, rid);
            }
            return PullStatus.Row;
        }

        // Streaming mode (single-source derived table).
        SelectCursor? child = _childCursor;
        if (child is null)
        {
            _eof = true;
            row = default;
            return PullStatus.End;
        }

        bool[]? referenced = _referencedColumns;
        _lastRowUnionMoveFailure = null;
        _lastRowUnionFailureDetail = null;
        while (!child.Eof)
        {
            SqlFailure? rowUnionMoveFail = null;
            UnionRowFailureDetail? rowUnionFailDetail = null;
            if (child.FetchFailure is { } fetch)
            {
                if (_propagateUnionRowFailures && child.CurrentUnionRowMoveFailure is { } unionMove)
                {
                    rowUnionMoveFail = unionMove;
                    rowUnionFailDetail = child.CurrentUnionRowFailureDetail;
                }
                else
                {
                    failure = fetch;
                    row = default;
                    return PullStatus.Failure;
                }
            }
            bool thisRowUnordered = false;
            bool rowDeleted = false;
            RowId thisBaseRowId = TracksBaseRowIds() && child.TryStandCurrentRowId(0, out RowId innerRid)
                ? innerRid
                : default;
            NativeVariant[] rowVals = _anyReferenced ? new NativeVariant[_width] : [];
            if (_anyReferenced)
            {
                for (int c = 0; c < _width; c++)
                {
                    if (referenced is not null && !referenced[c])
                    {
                        continue;
                    }
                    if (!child.Read(c, out NativeVariant v, out SqlFailure? readFail, anyOrder: true, out bool colUnordered))
                    {
                        for (int clean = 0; clean < c; clean++)
                        {
                            SelectValues.Clear(ref rowVals[clean]);
                        }
                        if ((_skipDeletedRows || context.SkipDeletedRows) && readFail is { IsNotModelled: false, Number: 3167 })
                        {
                            rowDeleted = true;
                            break;
                        }
                        failure = readFail! with { Phase = SqlPhase.Open };
                        row = default;
                        return PullStatus.Failure;
                    }
                    thisRowUnordered |= colUnordered;
                    rowVals[c] = SelectValues.Copy(v);
                }
            }
            else if (child.HasAmbiguity)
            {
                thisRowUnordered = true;
            }

            child.MoveNext();
            if (rowDeleted)
            {
                continue;
            }
            _lastRowBaseRowId = thisBaseRowId;

            long idx = _streamIndex++;
            _lastRowUnordered = thisRowUnordered;
            _lastRowUnionMoveFailure = rowUnionMoveFail;
            _lastRowUnionFailureDetail = rowUnionFailDetail;
            _childUnordered |= thisRowUnordered;
            RowId rid = EncodeDerivedRowId(idx);
            if (_emitTupleRowIds)
            {
                var tuple = new RowId?[_totalSources];
                tuple[_sourceSlot] = rid;
                row = new PhysicalRow
                {
                    PrimaryRowId = rid,
                    TupleRowIds = tuple,
                    MaterializedValues = rowVals,
                    OrderToken = idx,
                };
            }
            else
            {
                row = PhysicalRow.FromValues(rowVals, idx, rid);
            }
            return PullStatus.Row;
        }

        if (child.FetchFailure is { } last)
        {
            failure = last;
            row = default;
            return PullStatus.Failure;
        }

        _eof = true;
        row = default;
        return PullStatus.End;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ResetState();
    }

    private void ResetState()
    {
        _childCursor?.Dispose();
        _childCursor = null;
        if (_ownsMaterializedRows && _materializedRows is not null)
        {
            ClearOwnedRows(_materializedRows);
        }
        _materializedRows = null;
        _ownsMaterializedRows = false;
        _pos = 0;
        _streamIndex = 0;
        _childUnordered = false;
        _lastRowUnordered = false;
        _eof = false;
    }

    internal static void ClearOwnedRows(List<NativeVariant[]> rows)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            NativeVariant[] row = rows[i];
            for (int c = 0; c < row.Length; c++)
            {
                SelectValues.Clear(ref row[c]);
            }
        }
        rows.Clear();
    }

    private static IReadOnlyList<NativeVariant?>? CopyParametersAsNullable(NativeVariant[] parameters)
    {
        if (parameters.Length == 0)
        {
            return null;
        }
        var copy = new NativeVariant?[parameters.Length];
        for (int i = 0; i < parameters.Length; i++)
        {
            copy[i] = parameters[i];
        }
        return copy;
    }

    /// <summary>
    /// Live single-source <c>FROM (SELECT ...)</c> execution entry point for <see cref="SelectCursor"/>,
    /// replacing the inline derived-table loop in <c>SelectCursor.Qualifying</c> (Wave R7).
    /// </summary>
    internal static List<ResultRow>? ExecuteSingleSourceForCursor(
        IFamily3ExecutionHost host,
        out SqlFailure? failure)
    {
        failure = null;
        BoundSelect plan = host.Plan;
        BoundSelect sub = plan.Sources[0].Subquery!;
        bool[] referenced = plan.Sources[0].ReferencedColumns!;
        bool anyReferenced = referenced.Any(static r => r);
        host.DerivedWidth = anyReferenced ? referenced.Length : 0;

        bool elideInnerOrder = Family3ExecutionHelpers.CanElideDerivedOrderForAggregate(plan, host.Kind);

        // evidence/r-par-1/err-union-bad-late-arm (f656b5c036.a1 call 93):
        // outer Snapshot non-percent TOP N (no ORDER BY, WHERE, GROUP BY, or DISTINCT) over a pure
        // UNION ALL derived subquery (no ORDER BY) stops pulling once N rows are collected, so an
        // unreached late failing arm is never evaluated.
        int? subRowLimit = host.Kind == ResultKind.Snapshot
            && plan.Top is { Percent: false, Count: >= 1 and <= int.MaxValue } topLimit
            && plan.Order.Count == 0
            && plan.Where is null
            && !plan.Grouped
            && plan.Predicate == SelectPredicate.All
            && sub.IsUnion
            && sub.Order.Count == 0
            && sub.ArmAll.All(static all => all)
                ? (int)Math.Floor(topLimit.Count)
                : null;

        PhysicalPlanNode meta = Family2ExecutionHelpers.CreateSyntheticNode(
            operatorId: 1,
            kind: PhysicalOperatorKind.DerivedScope,
            segmentId: "derived:0",
            sourceName: plan.Sources[0].ScopeName,
            contract: Family3ExecutionHelpers.DefaultSyntheticContract);

        bool propagateUnionRowFailures = host is IFamily4ExecutionHost
            && !host.IsSubquery
            && plan.Order.Count == 0
            && !plan.Grouped
            && plan.Predicate == SelectPredicate.All
            && plan.Top is not { Percent: true }
            && sub.IsUnion
            && sub.Order.Count == 0
            && sub.ArmAll.All(static all => all);

        using var op = new DerivedScopeOp(
            meta,
            sub,
            sourceSlot: 0,
            referencedColumns: referenced,
            elideInnerOrder: elideInnerOrder,
            derivedRowLimit: subRowLimit,
            skipDeletedRows: host.SkipDeletedRows,
            trackUnordered: true,
            materializeAllAtOpen: false,
            explicitParameters: host.CopyNullableParameters(),
            propagateUnionRowFailures: propagateUnionRowFailures);

        var ctx = new PhysicalExecutionContext(
            host.Database,
            plan,
            host.Kind,
            host.Parameters,
            host.ExecutionOptions,
            cancellationToken: host.CancellationToken)
        {
            SkipDeletedRows = host.SkipDeletedRows,
            IsSubquery = host.IsSubquery,
        };

        if (!op.Open(ctx, out failure))
        {
            return null;
        }

        var roots = new List<ResultRow>();
        bool derivedUnordered = false;
        List<NativeVariant> derivedSlots = host.DerivedSlots;
        int derivedWidth = host.DerivedWidth;
        IFamily4ExecutionHost? f4Host = host as IFamily4ExecutionHost;

        while (true)
        {
            PullStatus status = op.PullNext(ctx, out PhysicalRow physRow, out failure);
            if (status == PullStatus.Failure)
            {
                return null;
            }
            if (status == PullStatus.End)
            {
                break;
            }

            int derivedIdx = anyReferenced ? derivedSlots.Count / derivedWidth : 0;
            if (anyReferenced && physRow.MaterializedValues is { } vals)
            {
                for (int c = 0; c < vals.Length; c++)
                {
                    derivedSlots.Add(vals[c]);
                    vals[c] = default; // ownership transferred to host.DerivedSlots
                }
            }

            var row = new ResultRow(op.LastRowBaseRowId, -1, roots.Count, derivedIdx);
            SqlFailure? rowUnionFail = propagateUnionRowFailures ? op.LastRowUnionMoveFailure : null;
            bool? whereResult;
            if (rowUnionFail is not null && plan.Where is not null)
            {
                UnionRowFailureDetail? detail = op.LastRowUnionFailureDetail;
                if (detail is null)
                {
                    failure = rowUnionFail with { Phase = SqlPhase.Open };
                    return null;
                }
                for (int c = 0; c < detail.ColumnFailed.Length; c++)
                {
                    if (detail.ColumnFailed[c]
                        && plan.Where.UsesSlotInRange(BoundSelect.DerivedSlot0 + c, BoundSelect.DerivedSlot0 + c + 1))
                    {
                        // Outer WHERE references a column whose expression failed on this UNION ALL row:
                        // do not evaluate WHERE against the nulled row and silently mask the failure.
                        failure = detail.Underlying with { Phase = SqlPhase.Open };
                        return null;
                    }
                }
                int baseSlot = derivedIdx * derivedWidth;
                if (anyReferenced)
                {
                    for (int c = 0; c < derivedWidth; c++)
                    {
                        derivedSlots[baseSlot + c] = detail.SurvivingValues[c];
                    }
                }
                try
                {
                    whereResult = host.WhereRow(row, out failure);
                }
                finally
                {
                    if (anyReferenced)
                    {
                        for (int c = 0; c < derivedWidth; c++)
                        {
                            derivedSlots[baseSlot + c] = ScalarLiterals.Null;
                        }
                    }
                }
            }
            else
            {
                whereResult = host.WhereRow(row, out failure);
            }
            if (whereResult is not bool keep)
            {
                return null;
            }
            if (keep)
            {
                if (rowUnionFail is not null && f4Host is not null)
                {
                    if (roots.Count == 0)
                    {
                        // Row 0 failure in Snapshot/Dynaset UNION ALL fails Open eagerly (never silently stored at index 0).
                        failure = (op.LastRowUnionFailureDetail?.Underlying ?? rowUnionFail) with { Phase = SqlPhase.Open };
                        return null;
                    }
                    f4Host.UnionRowMoveFailures ??= [];
                    f4Host.UnionRowMoveFailures[roots.Count] = rowUnionFail;
                }
                derivedUnordered |= op.LastRowUnordered;
                roots.Add(row);
            }
            else if (anyReferenced)
            {
                for (int c = 0; c < derivedWidth; c++)
                {
                    int at = derivedSlots.Count - 1;
                    NativeVariant tmp = derivedSlots[at];
                    SelectValues.Clear(ref tmp);
                    derivedSlots.RemoveAt(at);
                }
            }
        }

        host.DerivedTableUnordered = derivedUnordered && roots.Count > 1;
        return roots;
    }

    /// <summary>
    /// Materializes a joined derived table into <c>host.JoinedDerived[sourceIndex]</c> via live
    /// <see cref="DerivedScopeOp"/> (replacing <c>SelectCursor.MaterializeJoinedDerived</c>, Wave R7).
    /// </summary>
    internal static List<NativeVariant[]>? MaterializeJoinedDerivedForHost(
        IFamily3ExecutionHost host,
        int sourceIndex,
        out SqlFailure? failure)
    {
        failure = null;
        if (host.JoinedDerived![sourceIndex] is { } cached)
        {
            return cached;
        }
        BoundSelect sub = host.Plan.Sources[sourceIndex].Subquery!;
        bool[] referenced = host.Plan.Sources[sourceIndex].ReferencedColumns!;

        PhysicalPlanNode meta = Family2ExecutionHelpers.CreateSyntheticNode(
            operatorId: sourceIndex + 1,
            kind: PhysicalOperatorKind.DerivedScope,
            segmentId: $"derived:{sourceIndex}",
            sourceName: host.Plan.Sources[sourceIndex].ScopeName,
            contract: Family3ExecutionHelpers.DefaultSyntheticContract);

        using var op = new DerivedScopeOp(
            meta,
            sub,
            sourceSlot: sourceIndex,
            referencedColumns: referenced,
            elideInnerOrder: false,
            derivedRowLimit: null,
            skipDeletedRows: host.SkipDeletedRows,
            trackUnordered: true,
            materializeAllAtOpen: true,
            explicitParameters: host.CopyNullableParameters());

        var ctx = new PhysicalExecutionContext(
            host.Database,
            host.Plan,
            host.Kind,
            host.Parameters,
            host.ExecutionOptions,
            cancellationToken: host.CancellationToken)
        {
            SkipDeletedRows = host.SkipDeletedRows,
            IsSubquery = host.IsSubquery,
        };

        if (!op.Open(ctx, out failure))
        {
            return null;
        }

        List<NativeVariant[]> rows = op.TakeMaterializedRows()!;
        host.JoinedDerived[sourceIndex] = rows;
        if (host.JoinedDerivedBaseRowIds is not null)
        {
            host.JoinedDerivedBaseRowIds[sourceIndex] = op.TakeMaterializedBaseRowIds();
        }
        host.JoinedDerivedOrdered![sourceIndex] = op.IsOrdered;
        return rows;
    }
}
