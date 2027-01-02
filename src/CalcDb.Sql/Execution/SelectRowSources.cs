using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Specialization;
using CalcDb.Sql.Spill;
using CalcDb.Values;

namespace CalcDb.Sql.Execution;

/// <summary>
/// How <see cref="SelectCursor.TryRecordCount"/> models ACE 16's four general SELECT population modes (CUR-POP;
/// <c>evidence/r-q117-dao-count-and-positions/plain-accdb</c> et al., identical across ACCDB and Jet 4 MDB).
/// </summary>
internal enum PopulationMode : byte
{
    /// <summary>Mode 1 — Eager full: populated whole at open (0 when empty).</summary>
    CompleteAtOpen,

    /// <summary>Mode 2 — Chunked 500-row fill: 1 at open (0 when empty), +500 per frontier crossed (1, 501, 1001, ...), full at MoveLast/EOF.</summary>
    LazyChunk500,

    /// <summary>Mode 3 — Row-by-row streaming: 1 at open (0 when empty), +1 per forward row discovered, full at MoveLast/EOF.</summary>
    LazyRowByRow,

    /// <summary>Mode 4a — ForwardOnly (8): 0 when empty, streams 1..N per forward step, -1 at EOF.</summary>
    ForwardOnlyLazy,

    /// <summary>Mode 4b — FROM-less scalar SELECT on Dynaset/Snapshot: 0 when empty, 1 on row 0, -1 at BOF or EOF.</summary>
    NoFromScalar,

    /// <summary>Unsupported cursor kind; refused by name.</summary>
    Unrecorded,
}

/// <summary>What an open computed: constant values and types, live plan/tracker state, and the materialized or streamed rows.</summary>
internal sealed class Prepared
{
    public required ISqlDatabase Database { get; init; }

    public required IReadOnlyList<ResultColumn> Columns { get; init; }

    public NativeVariant[]? PivotCells { get; init; }

    public int RowHeadingCount { get; init; }

    public int PivotWidth { get; init; }

    public required NativeVariant[] Constants { get; init; }

    public required bool[] ConstantIsGuid { get; init; }

    public required int?[] Types { get; init; }

    public required string?[] TypeOpen { get; init; }

    /// <summary>The failure every read of a column gives (a folded constant that does not fit its static type), or null.</summary>
    public required SqlFailure?[] ReadFailures { get; init; }

    public List<ResultRow>? Rows { get; init; }

    public required List<NativeVariant> Slots { get; init; }

    public int SlotWidth { get; init; }

    public required List<NativeVariant> DerivedSlots { get; init; }

    public int DerivedWidth { get; init; }

    public List<NativeVariant[]>?[]? JoinedDerived { get; init; }

    public List<RowId?>?[]? JoinedDerivedBaseRowIds { get; init; }

    public required List<NativeVariant> ComplexSlots { get; init; }

    public int ComplexWidth { get; init; }

    /// <summary>The joined tuples, a row id or a Null extension per source slot (empty for one source).</summary>
    public required List<RowId?> Tuples { get; init; }

    public required NativeVariant[] Parameters { get; init; }

    public required NativeVariant[] OuterValues { get; init; }

    public NativeVariant[]? SubqueryCells { get; init; }

    public bool[]? CachedValid { get; init; }

    public bool IsSubquery { get; init; }

    public bool JoinOrderIdentified { get; init; }

    public int TwoTableOuterSlot { get; init; } = -1;

    public bool TopExpandedTies { get; init; }

    public Ambiguity? Ambiguity { get; init; }

    public PopulationMode PopulationMode { get; init; }

    public int InitialCandidateCount { get; init; }

    public string? PopulationOpenName { get; init; }

    public string? PopulationOpenDetail { get; init; }

    /// <summary>An opened live Family 1 <see cref="IPhysicalOperator"/> feeding <see cref="OccurrenceStore{T}"/> incrementally via scalar <c>PullNext</c> (Wave R5).</summary>
    public IPhysicalOperator? StreamOperator { get; init; }

    public PhysicalExecutionContext? StreamOperatorContext { get; init; }

    public bool StreamMaterializesValues { get; init; }

    public bool RootReportedByLiveOperator { get; init; }

    public PhysicalPlan? InstalledPhysicalPlan { get; init; }

    public PlanExecutionTracker? LivePlanTracker { get; init; }

    /// <summary>An opened index navigator for a streamed single-table unordered dynaset (CUR-POP / PAR-ORDER).</summary>
    public IndexNavigator? StreamIndex { get; init; }

    /// <summary>Storage-ordered candidate <see cref="RowId"/>s narrowed by an indexed AND-conjunct range.</summary>
    public RowId[]? StreamCandidates { get; init; }

    /// <summary>Per-row <c>MoveNext</c> failures (ACE 3071) recorded for pure <c>UNION ALL</c> failing rows (<c>r-sql-1/union-error-order</c>).</summary>
    public Dictionary<int, SqlFailure>? UnionRowMoveFailures { get; init; }

    public Dictionary<int, UnionRowFailureDetail>? UnionRowFailureDetails { get; init; }

    public Dictionary<(int Row, int Col), SqlFailure>? UnionCellReadFailures { get; init; }

    public SqlExecutionOptions? ExecutionOptions { get; init; }

    public bool ExecutedCoveringIndexScan { get; init; }

    public bool ExecutedFamily1Pipeline { get; init; }

    public bool ExecutedGraceHashJoin { get; init; }

    public bool ExecutedIndexedNestedLoopJoin { get; init; }

    public bool ExecutedMergeJoin { get; init; }

    public bool ExecutedNestedLoopJoin { get; init; }

    public long ExecutedInljSeekCount { get; init; }
}

/// <summary>
/// The runs of a materialized result whose order inside the run is not identified, with, per run, the columns on which
/// its rows differ (a read of such a column at such a row is not decided by the records).
/// </summary>
internal sealed class Ambiguity(int[] run, List<bool[]> differs, List<string> reasons)
{
    public string? Differs(int row, int column) =>
        row >= 0 && row < run.Length && run[row] is int r and >= 0 && differs[r][column] ? reasons[r] : null;
}

internal interface IPendingWhereSource
{
    bool HasPausedFailure { get; }
    bool TryTakeFailureForIndex(int targetIndex, out SqlFailure? failure);
    bool TryTakeFailureForAny(out SqlFailure? failure);
}

/// <summary>
/// Incremental scalar <see cref="IOrderedSource{T}"/> adapter over a live <see cref="IPhysicalOperator"/> pipeline
/// (Book II-11 §4, <c>T-SQL-19</c>, Master Plan §5.3). Strictly calls scalar <see cref="IPhysicalOperator.PullNext"/>
/// so <see cref="OccurrenceStore{T}"/> lazy-chunk population and row-2 WHERE error timing match ACE bit-for-bit.
/// </summary>
internal sealed class OperatorRowSource(
    SelectCursor owner,
    IPhysicalOperator op,
    PhysicalExecutionContext ctx,
    bool materializesValues) : IOrderedSource<ResultRow>, IPendingWhereSource, IDisposable
{
    private int _emittedCount;
    private int _pendingIndex = -1;
    private SqlFailure? _pendingFailure;
    private bool _disposed;

    public bool HasPausedFailure => _pendingFailure is not null;

    public bool TryTakeFailureForIndex(int targetIndex, out SqlFailure? failure)
    {
        if (_pendingFailure is { } f && targetIndex >= _pendingIndex)
        {
            failure = f;
            _pendingFailure = null;
            _pendingIndex = -1;
            return true;
        }
        failure = null;
        return false;
    }

    public bool TryTakeFailureForAny(out SqlFailure? failure)
    {
        if (_pendingFailure is { } f)
        {
            failure = f;
            _pendingFailure = null;
            _pendingIndex = -1;
            return true;
        }
        failure = null;
        return false;
    }

    public ResultRow? Next(ResultRow? after)
    {
        if (_pendingFailure is not null || _disposed)
        {
            return null;
        }
        PullStatus status = op.PullNext(ctx, out PhysicalRow row, out SqlFailure? fail);
        switch (status)
        {
            case PullStatus.Row:
                _emittedCount++;
                if (materializesValues && row.MaterializedValues is { } vals && owner.MaterializedRows is not null)
                {
                    int matIdx = owner.MaterializedRows.Count;
                    owner.MaterializedRows.Add((vals, row.MaterializedFlags));
                    return new ResultRow(row.PrimaryRowId, -1, matIdx);
                }
                if (row.MaterializedValues is not null)
                {
                    CoveringIndexKeyDecoder.ClearDecoded(row.MaterializedValues);
                }
                return new ResultRow(row.PrimaryRowId, -1, -1);

            case PullStatus.Failure:
                _pendingFailure = fail!;
                _pendingIndex = _emittedCount;
                return null;

            default:
                return null;
        }
    }

    public ResultRow? Previous(ResultRow? before) => null;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        op.Dispose();
    }
}

/// <summary>The streamed rows: the storage scan (or narrowed storage-ordered candidate rows) through the WHERE.</summary>
internal sealed class FilteredScan(SelectCursor owner, RowId[]? candidates = null) : IOrderedSource<ResultRow>, IPendingWhereSource
{
    private RowId? _lastScanned;
    private int _candidatePos;
    private int _emittedCount;
    private int _pendingIndex = -1;
    private SqlFailure? _pendingFailure;

    public bool HasPausedFailure => _pendingFailure is not null;

    public bool TryTakeFailureForIndex(int targetIndex, out SqlFailure? failure)
    {
        if (_pendingFailure is { } f && targetIndex >= _pendingIndex)
        {
            failure = f;
            _pendingFailure = null;
            _pendingIndex = -1;
            return true;
        }
        failure = null;
        return false;
    }

    public bool TryTakeFailureForAny(out SqlFailure? failure)
    {
        if (_pendingFailure is { } f)
        {
            failure = f;
            _pendingFailure = null;
            _pendingIndex = -1;
            return true;
        }
        failure = null;
        return false;
    }

    public ResultRow? Next(ResultRow? after)
    {
        if (_pendingFailure is not null)
        {
            return null;
        }
        RowReader reader = owner.PrimaryReader;
        ExpressionEvaluator? where = owner.GetWhereEvaluator();
        if (candidates is not null)
        {
            while (_candidatePos < candidates.Length)
            {
                RowId r = candidates[_candidatePos++];
                reader.Position(r);
                if (where is null)
                {
                    _emittedCount++;
                    return new ResultRow(r, -1, -1);
                }
                switch (SelectCursor.TestWhereRaw(reader, where, owner, out ExpressionFailure? candFail))
                {
                    case RowTest.Match:
                        _emittedCount++;
                        return new ResultRow(r, -1, -1);
                    case RowTest.Failed:
                        if (owner.SkipDeletedRows && !candFail!.IsNotModelled && candFail.Number == 3167)
                        {
                            continue;
                        }
                        SqlFailure fail = owner.IsSubquery || owner.Plan.IsDomainAggregate || where.LastFailureWasSubqueryOrDomain
                            ? SqlFailure.Of(candFail!, SqlPhase.Open, owner.Plan.Source, 0, owner.Plan.Source.Length)
                            : SqlFailure.Of(candFail!, SqlPhase.Fetch, owner.Plan.Source, 0, owner.Plan.Source.Length);
                        _pendingFailure = fail;
                        _pendingIndex = _emittedCount;
                        return null;
                }
            }
            return null;
        }
        RowId? cursor = _lastScanned ?? after?.Root;
        for (RowId? root = reader.Scan.Next(cursor); root is { } r; root = reader.Scan.Next(r))
        {
            _lastScanned = r;
            reader.Position(r);
            if (where is null)
            {
                _emittedCount++;
                return new ResultRow(r, -1, -1);
            }
            switch (SelectCursor.TestWhereRaw(reader, where, owner, out ExpressionFailure? scanFail))
            {
                case RowTest.Match:
                    _emittedCount++;
                    return new ResultRow(r, -1, -1);
                case RowTest.Failed:
                    if (owner.SkipDeletedRows && !scanFail!.IsNotModelled && scanFail.Number == 3167)
                    {
                        continue;
                    }
                    SqlFailure fail = owner.IsSubquery || owner.Plan.IsDomainAggregate || where.LastFailureWasSubqueryOrDomain
                        ? SqlFailure.Of(scanFail!, SqlPhase.Open, owner.Plan.Source, 0, owner.Plan.Source.Length)
                        : SqlFailure.Of(scanFail!, SqlPhase.Fetch, owner.Plan.Source, 0, owner.Plan.Source.Length);
                    _pendingFailure = fail;
                    _pendingIndex = _emittedCount;
                    return null;
            }
        }
        if (reader.Scan.LastFailure is { } storage)
        {
            owner.RecordFetchFailure(SqlFailure.Open(SqlPhase.Fetch, "NotModelled.Storage", storage.Predicate));
        }
        return null;
    }

    public ResultRow? Previous(ResultRow? before) => null;
}

/// <summary>The streamed rows of an unordered single-table dynaset walked through an index (with optional WHERE).</summary>
internal sealed class FilteredIndexScan(SelectCursor owner, IndexNavigator navigator) : IOrderedSource<ResultRow>, IPendingWhereSource
{
    private IndexPosition? _last;
    private int _emittedCount;
    private int _pendingIndex = -1;
    private SqlFailure? _pendingFailure;

    public bool HasPausedFailure => _pendingFailure is not null;

    public bool TryTakeFailureForIndex(int targetIndex, out SqlFailure? failure)
    {
        if (_pendingFailure is { } f && targetIndex >= _pendingIndex)
        {
            failure = f;
            _pendingFailure = null;
            _pendingIndex = -1;
            return true;
        }
        failure = null;
        return false;
    }

    public bool TryTakeFailureForAny(out SqlFailure? failure)
    {
        if (_pendingFailure is { } f)
        {
            failure = f;
            _pendingFailure = null;
            _pendingIndex = -1;
            return true;
        }
        failure = null;
        return false;
    }

    public ResultRow? Next(ResultRow? after)
    {
        if (_pendingFailure is not null)
        {
            return null;
        }
        RowReader reader = owner.PrimaryReader;
        ExpressionEvaluator? where = owner.GetWhereEvaluator();
        IndexPosition? pos = _last is { } prev ? navigator.Next(prev) : navigator.First();
        for (; pos is { } p; pos = navigator.Next(p))
        {
            _last = p;
            reader.Position(p.Row);
            if (where is null)
            {
                _emittedCount++;
                return new ResultRow(p.Row, -1, -1);
            }
            switch (SelectCursor.TestWhereRaw(reader, where, owner, out ExpressionFailure? ixFail))
            {
                case RowTest.Match:
                    _emittedCount++;
                    return new ResultRow(p.Row, -1, -1);
                case RowTest.Failed:
                    if (owner.SkipDeletedRows && !ixFail!.IsNotModelled && ixFail.Number == 3167)
                    {
                        continue;
                    }
                    SqlFailure fail = owner.IsSubquery || owner.Plan.IsDomainAggregate || where.LastFailureWasSubqueryOrDomain
                        ? SqlFailure.Of(ixFail!, SqlPhase.Open, owner.Plan.Source, 0, owner.Plan.Source.Length)
                        : SqlFailure.Of(ixFail!, SqlPhase.Fetch, owner.Plan.Source, 0, owner.Plan.Source.Length);
                    _pendingFailure = fail;
                    _pendingIndex = _emittedCount;
                    return null;
            }
        }
        if (navigator.LastFailure is { } storage)
        {
            owner.RecordFetchFailure(SqlFailure.Open(SqlPhase.Fetch, "NotModelled.Storage", storage.Predicate));
        }
        return null;
    }

    public ResultRow? Previous(ResultRow? before) => null;
}

/// <summary>A result computed at open, in its order.</summary>
internal sealed class ListSource(List<ResultRow> rows) : IOrderedSource<ResultRow>
{
    public ResultRow? Next(ResultRow? after)
    {
        int next = after is { } a ? a.Index + 1 : 0;
        return next < rows.Count ? rows[next] : null;
    }

    public ResultRow? Previous(ResultRow? before)
    {
        int previous = before is { } b ? b.Index - 1 : rows.Count - 1;
        return previous >= 0 && previous < rows.Count ? rows[previous] : null;
    }
}
