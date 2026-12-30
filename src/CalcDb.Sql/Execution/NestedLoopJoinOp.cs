using CalcDb.Expressions;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
using CalcDb.Values;

namespace CalcDb.Sql.Execution;

/// <summary>
/// Streaming Family 3 <see cref="IPhysicalOperator"/> nested-loop join supporting <c>INNER</c>, <c>LEFT</c>,
/// <c>RIGHT</c>, <c>CROSS</c>, <c>SEMI</c>, and <c>ANTI</c> (including 3VL <c>NullAwareAnti</c>) with
/// <b>ZERO <c>PairBudget</c> cap</b> (Book v1.3 II-11 §§4, 8, 33, Master Plan §5.3, Wave R7).
/// <para>
/// Streams outer rows one at a time against the buffered inner input, enabling O(1)-output early termination
/// (e.g. <c>TOP 25</c> over a &gt;4M-pair cross join) while preserving exact ACE row-ordering invariants,
/// <c>PreservedOnFilter</c> semantics, and <c>PAR-ORDER</c> multi-match tracking.
/// </para>
/// </summary>
public sealed class NestedLoopJoinOp : IPhysicalOperator
{
    private readonly IPhysicalOperator _leftInput;
    private readonly IPhysicalOperator _rightInput;
    private readonly LogicalJoinKind _joinKind;
    private readonly bool _nullAwareAnti;
    private readonly int _totalSources;
    private readonly int _leftSingleSlot;
    private readonly int _rightSingleSlot;
    private readonly JoinTuplePredicate? _predicate;
    private readonly JoinTuplePredicate3Vl? _predicate3Vl;
    private readonly JoinTuplePredicate? _preservedFilter;
    private readonly bool _rightAsOuter;
    private readonly bool _reverseInner;
    private readonly bool _trackMultiMatchRuns;

    private IPhysicalOperator _outerOp = null!;
    private IPhysicalOperator _innerOp = null!;
    private int _outerSingleSlot;
    private int _innerSingleSlot;
    private readonly List<RowId?[]> _innerRows = [];
    private RowId?[]? _currentOuter;
    private readonly RowId?[] _probeTuple;
    private int _innerIndex;
    private int _outerMatchCount;
    private int _outerEmitStart;
    private int _emittedCount;
    private int _maxMatchesPerOuter;
    private List<(int Start, int Count)>? _multiMatchRuns;
    private long _orderToken;
    private bool _eof;
    private bool _disposed;

    internal NestedLoopJoinOp(
        PhysicalPlanNode metadata,
        IPhysicalOperator leftInput,
        IPhysicalOperator rightInput,
        LogicalJoinKind joinKind,
        int totalSources,
        int leftSingleSlot = -1,
        int rightSingleSlot = -1,
        JoinTuplePredicate? predicate = null,
        JoinTuplePredicate3Vl? predicate3Vl = null,
        JoinTuplePredicate? preservedFilter = null,
        bool rightAsOuter = false,
        bool reverseInner = false,
        bool nullAwareAnti = false,
        bool trackMultiMatchRuns = false)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(leftInput);
        ArgumentNullException.ThrowIfNull(rightInput);
        if (joinKind == LogicalJoinKind.Anti && nullAwareAnti && predicate3Vl is null)
        {
            throw new ArgumentException("NullAwareAnti NestedLoopJoinOp requires a 3VL predicate (T-SQL-28).", nameof(predicate3Vl));
        }
        Metadata = metadata;
        _leftInput = leftInput;
        _rightInput = rightInput;
        _joinKind = joinKind;
        _nullAwareAnti = nullAwareAnti;
        _totalSources = Math.Max(1, totalSources);
        _leftSingleSlot = leftSingleSlot;
        _rightSingleSlot = rightSingleSlot;
        _predicate = predicate;
        _predicate3Vl = predicate3Vl;
        _preservedFilter = preservedFilter;
        _rightAsOuter = rightAsOuter || joinKind == LogicalJoinKind.Right;
        _reverseInner = reverseInner;
        _trackMultiMatchRuns = trackMultiMatchRuns;
        _probeTuple = new RowId?[_totalSources];
    }

    public PhysicalPlanNode Metadata { get; }

    /// <summary>Maximum number of inner matches observed for any single outer row.</summary>
    public int MaxMatchesPerOuter => _maxMatchesPerOuter;

    /// <summary>Contiguous output runs where one outer row matched multiple inner rows (for <c>PAR-ORDER</c>).</summary>
    public IReadOnlyList<(int Start, int Count)>? MultiMatchRuns => _multiMatchRuns;

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(context);
        failure = null;
        _innerRows.Clear();
        _currentOuter = null;
        _innerIndex = 0;
        _outerMatchCount = 0;
        _outerEmitStart = 0;
        _emittedCount = 0;
        _maxMatchesPerOuter = 0;
        _multiMatchRuns = null;
        _orderToken = 0;
        _eof = false;

        if (!_leftInput.Open(context, out failure) || !_rightInput.Open(context, out failure))
        {
            return false;
        }

        if (_rightAsOuter)
        {
            _outerOp = _rightInput;
            _innerOp = _leftInput;
            _outerSingleSlot = _rightSingleSlot;
            _innerSingleSlot = _leftSingleSlot;
        }
        else
        {
            _outerOp = _leftInput;
            _innerOp = _rightInput;
            _outerSingleSlot = _leftSingleSlot;
            _innerSingleSlot = _rightSingleSlot;
        }

        // Materialize inner side only (outer side streams row-by-row with zero full-product materialization!).
        int steps = 0;
        while (true)
        {
            if ((++steps & 4095) == 0 && context.CancellationToken.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                return false;
            }
            PullStatus st = _innerOp.PullNext(context, out PhysicalRow innerRow, out failure);
            if (st == PullStatus.Failure)
            {
                return false;
            }
            if (st == PullStatus.End)
            {
                break;
            }
            _innerRows.Add(Family3ExecutionHelpers.MaterializeTupleCopy(in innerRow, _innerSingleSlot, _totalSources));
        }

        if (_reverseInner && _innerRows.Count > 1)
        {
            _innerRows.Reverse();
        }

        context.MarkOperatorExecuted(Metadata.OperatorId);
        return true;
    }

    public PullStatus PullNext(PhysicalExecutionContext context, out PhysicalRow row, out SqlFailure? failure)
    {
        failure = null;
        if (_eof)
        {
            row = default;
            return PullStatus.End;
        }

        bool isOuterPreserving = _joinKind is LogicalJoinKind.Left or LogicalJoinKind.Right;
        bool isSemi = _joinKind == LogicalJoinKind.Semi;
        bool isAnti = _joinKind == LogicalJoinKind.Anti;
        int checkCounter = 0;

        while (true)
        {
            if ((++checkCounter & 4095) == 0 && context.CancellationToken.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                row = default;
                return PullStatus.Failure;
            }

            if (_currentOuter is null)
            {
                PullStatus ost = _outerOp.PullNext(context, out PhysicalRow outerPhys, out failure);
                if (ost == PullStatus.Failure)
                {
                    row = default;
                    return PullStatus.Failure;
                }
                if (ost == PullStatus.End)
                {
                    _eof = true;
                    row = default;
                    return PullStatus.End;
                }
                RowId?[] outerTuple = Family3ExecutionHelpers.MaterializeTupleCopy(in outerPhys, _outerSingleSlot, _totalSources);

                if (_preservedFilter is not null)
                {
                    RowTest pt = _preservedFilter(outerTuple, out failure);
                    if (failure is not null || pt == RowTest.Failed)
                    {
                        failure ??= SqlFailure.Open(SqlPhase.Open, "NotModelled.OnFailure", "preserved-side ON predicate failed");
                        row = default;
                        return PullStatus.Failure;
                    }
                    if (pt == RowTest.NoMatch)
                    {
                        continue;
                    }
                }

                _currentOuter = outerTuple;
                _innerIndex = 0;
                _outerMatchCount = 0;
                _outerEmitStart = _emittedCount;
            }

            // SEMI / ANTI scan all inner rows for the current outer row before deciding whether to emit it.
            if (isSemi || isAnti)
            {
                bool matched = false;
                bool sawUnknown = false;
                for (int i = 0; i < _innerRows.Count; i++)
                {
                    if ((i & 4095) == 0 && context.CancellationToken.IsCancellationRequested)
                    {
                        failure = SqlFailure.Canceled(SqlPhase.Open);
                        row = default;
                        return PullStatus.Failure;
                    }
                    MergeIntoProbe(_currentOuter, _innerRows[i]);
                    if (_predicate3Vl is not null)
                    {
                        JoinPredicate3VlResult r3 = _predicate3Vl(_probeTuple, out failure);
                        if (r3 == JoinPredicate3VlResult.Failed || failure is not null)
                        {
                            failure ??= SqlFailure.Open(SqlPhase.Open, "NotModelled.OnFailure", "join predicate failed");
                            row = default;
                            return PullStatus.Failure;
                        }
                        if (r3 == JoinPredicate3VlResult.True)
                        {
                            matched = true;
                            break;
                        }
                        if (r3 == JoinPredicate3VlResult.Unknown)
                        {
                            sawUnknown = true;
                            if (isAnti && _nullAwareAnti)
                            {
                                break;
                            }
                        }
                    }
                    else if (_predicate is not null)
                    {
                        RowTest t = _predicate(_probeTuple, out failure);
                        if (t == RowTest.Failed || failure is not null)
                        {
                            failure ??= SqlFailure.Open(SqlPhase.Open, "NotModelled.OnFailure", "join predicate failed");
                            row = default;
                            return PullStatus.Failure;
                        }
                        if (t == RowTest.Match)
                        {
                            matched = true;
                            break;
                        }
                    }
                    else
                    {
                        matched = true;
                        break;
                    }
                }

                RowId?[] outerRef = _currentOuter;
                _currentOuter = null;

                bool emit = isSemi
                    ? matched
                    : !matched && !(_nullAwareAnti && sawUnknown);
                if (emit)
                {
                    _emittedCount++;
                    row = PhysicalRow.FromTuple((RowId?[])outerRef.Clone(), _orderToken++);
                    return PullStatus.Row;
                }
                continue;
            }

            // INNER / CROSS / LEFT / RIGHT: stream one matched pair per PullNext!
            while (_innerIndex < _innerRows.Count)
            {
                if ((_innerIndex & 4095) == 0 && context.CancellationToken.IsCancellationRequested)
                {
                    failure = SqlFailure.Canceled(SqlPhase.Open);
                    row = default;
                    return PullStatus.Failure;
                }

                RowId?[] innerTuple = _innerRows[_innerIndex++];
                MergeIntoProbe(_currentOuter, innerTuple);

                if (_joinKind != LogicalJoinKind.Cross && _predicate is not null)
                {
                    RowTest t = _predicate(_probeTuple, out failure);
                    if (t == RowTest.Failed || failure is not null)
                    {
                        failure ??= SqlFailure.Open(SqlPhase.Open, "NotModelled.OnFailure", "join predicate failed");
                        row = default;
                        return PullStatus.Failure;
                    }
                    if (t != RowTest.Match)
                    {
                        continue;
                    }
                }

                _outerMatchCount++;
                if (_outerMatchCount > _maxMatchesPerOuter)
                {
                    _maxMatchesPerOuter = _outerMatchCount;
                }
                _emittedCount++;
                row = PhysicalRow.FromTuple((RowId?[])_probeTuple.Clone(), _orderToken++);
                return PullStatus.Row;
            }

            // Finished all inner rows for _currentOuter.
            if (_trackMultiMatchRuns && _outerMatchCount > 1)
            {
                (_multiMatchRuns ??= []).Add((_outerEmitStart, _outerMatchCount));
            }

            RowId?[] finishedOuter = _currentOuter;
            _currentOuter = null;

            if (_outerMatchCount == 0 && isOuterPreserving)
            {
                if (_preservedFilter is not null)
                {
                    // evidence/r-q76-lab-ready-gate/having-without-groupby-and-join-on-conjuncts (60c3603df0.a1 calls 47-48):
                    // no unmatched preserved-side row passed c.City = 'Paris' in the fixture, so pre-filter vs inner-join demotion is undecided.
                    failure = SqlFailure.Open(
                        SqlPhase.Open,
                        "NotModelled.OuterJoinPreservedSideOnPredicate",
                        "a preserved-side row passing a LEFT JOIN preserved-side ON predicate with zero inner matches is not recorded (pre-filter vs inner-join demotion is undecided)");
                    row = default;
                    return PullStatus.Failure;
                }
                _emittedCount++;
                row = PhysicalRow.FromTuple((RowId?[])finishedOuter.Clone(), _orderToken++);
                return PullStatus.Row;
            }
        }
    }

    private void MergeIntoProbe(RowId?[] outer, RowId?[] inner)
    {
        for (int s = 0; s < _totalSources; s++)
        {
            _probeTuple[s] = outer[s] ?? inner[s];
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _innerRows.Clear();
        _leftInput.Dispose();
        _rightInput.Dispose();
    }
}
