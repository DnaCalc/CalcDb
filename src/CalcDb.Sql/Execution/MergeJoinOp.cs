using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Spill;
using CalcDb.Values;

namespace CalcDb.Sql.Execution;

/// <summary>
/// Streaming Family 3 sort-merge <see cref="IPhysicalOperator"/> for two inputs delivering matching sort/index
/// order on equi-join keys (<c>INNER</c>, <c>LEFT</c>, <c>RIGHT</c>, <c>SEMI</c>, <c>ANTI</c>), using a bounded
/// duplicate-key group replay buffer and <b>ZERO <c>PairBudget</c> cap</b> (Book v1.3 II-11 §§4, 33, Master Plan
/// §5.3, Wave R7).
/// </summary>
public sealed class MergeJoinOp : IPhysicalOperator
{
    private readonly IPhysicalOperator _leftInput;
    private readonly IPhysicalOperator _rightInput;
    private readonly LogicalJoinKind _joinKind;
    private readonly IReadOnlyList<PureEquiJoinKeyPair> _keyPairs;
    private readonly SqlKeyComparer _comparer;
    private readonly bool[] _keyDescending;
    private readonly int _totalSources;
    private readonly int _leftSingleSlot;
    private readonly int _rightSingleSlot;
    private readonly RowReader?[] _readers;
    private readonly List<NativeVariant[]>?[]? _joinedDerived;
    private readonly JoinTuplePredicate? _residualPredicate;

    private RowId?[]? _leftTuple;
    private RowId?[]? _rightTuple;
    private NativeVariant[] _leftKeys = [];
    private bool[] _leftOwned = [];
    private NativeVariant[] _rightKeys = [];
    private bool[] _rightOwned = [];
    private NativeVariant[] _groupKeys = [];
    private uint[] _seenTypeMasks = [];
    private readonly RowId?[] _probeTuple;

    private readonly List<RowId?[]> _rightGroup = [];
    private readonly List<bool> _rightGroupMatched = [];
    private bool _hasGroup;
    private int _replayIndex;
    private bool _leftMatchedInGroup;
    private int _unmatchedRightEmitIndex;
    private bool _emittingUnmatchedRightGroup;
    private long _orderToken;
    private bool _eof;
    private bool _needsFallback;
    private bool _disposed;

    internal MergeJoinOp(
        PhysicalPlanNode metadata,
        IPhysicalOperator leftInput,
        IPhysicalOperator rightInput,
        LogicalJoinKind joinKind,
        IReadOnlyList<PureEquiJoinKeyPair> keyPairs,
        SqlKeyComparer comparer,
        bool[] keyDescending,
        int totalSources,
        RowReader?[] readers,
        List<NativeVariant[]>?[]? joinedDerived = null,
        int leftSingleSlot = -1,
        int rightSingleSlot = -1,
        JoinTuplePredicate? residualPredicate = null)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(leftInput);
        ArgumentNullException.ThrowIfNull(rightInput);
        ArgumentNullException.ThrowIfNull(keyPairs);
        ArgumentNullException.ThrowIfNull(comparer);
        ArgumentNullException.ThrowIfNull(keyDescending);
        ArgumentNullException.ThrowIfNull(readers);
        if (keyPairs.Count == 0 || keyDescending.Length != keyPairs.Count)
        {
            throw new ArgumentException("MergeJoinOp requires at least one equi-join key pair matching keyDescending length.", nameof(keyPairs));
        }

        Metadata = metadata;
        _leftInput = leftInput;
        _rightInput = rightInput;
        _joinKind = joinKind;
        _keyPairs = keyPairs;
        _comparer = comparer;
        _keyDescending = keyDescending;
        _totalSources = Math.Max(1, totalSources);
        _readers = readers;
        _joinedDerived = joinedDerived;
        _leftSingleSlot = leftSingleSlot;
        _rightSingleSlot = rightSingleSlot;
        _residualPredicate = residualPredicate;
        _probeTuple = new RowId?[_totalSources];
    }

    public PhysicalPlanNode Metadata { get; }

    /// <summary>True if runtime key types proved incompatible for merge comparison and caller should fall back to scalar NLJ.</summary>
    public bool NeedsScalarFallback => _needsFallback;

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(context);
        failure = null;
        ClearBuffers();

        int k = _keyPairs.Count;
        _leftKeys = new NativeVariant[k];
        _leftOwned = new bool[k];
        _rightKeys = new NativeVariant[k];
        _rightOwned = new bool[k];
        _groupKeys = new NativeVariant[k];
        _seenTypeMasks = new uint[k];
        _orderToken = 0;
        _eof = false;
        _needsFallback = false;

        if (!_leftInput.Open(context, out failure) || !_rightInput.Open(context, out failure))
        {
            return false;
        }

        if (!AdvanceLeft(context, out failure) || !AdvanceRight(context, out failure))
        {
            return false;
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

        int steps = 0;
        while (true)
        {
            if ((++steps & 4095) == 0 && context.CancellationToken.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                row = default;
                return PullStatus.Failure;
            }

            // 1. Drain any unmatched RIGHT rows from a completed duplicate-key group (when residual predicate filtered some out).
            if (_emittingUnmatchedRightGroup)
            {
                while (_unmatchedRightEmitIndex < _rightGroup.Count)
                {
                    int idx = _unmatchedRightEmitIndex++;
                    if (!_rightGroupMatched[idx])
                    {
                        row = PhysicalRow.FromTuple((RowId?[])_rightGroup[idx].Clone(), _orderToken++);
                        return PullStatus.Row;
                    }
                }
                ClearRightGroup();
                _emittingUnmatchedRightGroup = false;
            }

            // 2. Continue replaying an active matching duplicate-key group against the current left row.
            if (_hasGroup && _leftTuple is not null)
            {
                while (_replayIndex < _rightGroup.Count)
                {
                    int rIdx = _replayIndex++;
                    MergeIntoProbe(_leftTuple, _rightGroup[rIdx]);
                    if (_residualPredicate is not null)
                    {
                        RowTest t = _residualPredicate(_probeTuple, out failure);
                        if (t == RowTest.Failed || failure is not null)
                        {
                            failure ??= SqlFailure.Open(SqlPhase.Open, "NotModelled.OnFailure", "merge join residual predicate failed");
                            row = default;
                            return PullStatus.Failure;
                        }
                        if (t != RowTest.Match)
                        {
                            continue;
                        }
                    }

                    _leftMatchedInGroup = true;
                    _rightGroupMatched[rIdx] = true;

                    if (_joinKind == LogicalJoinKind.Semi)
                    {
                        _replayIndex = _rightGroup.Count;
                        RowId?[] emitLeft = (RowId?[])_leftTuple.Clone();
                        if (!AdvanceLeftForGroup(context, out failure))
                        {
                            row = default;
                            return PullStatus.Failure;
                        }
                        row = PhysicalRow.FromTuple(emitLeft, _orderToken++);
                        return PullStatus.Row;
                    }
                    if (_joinKind == LogicalJoinKind.Anti)
                    {
                        _replayIndex = _rightGroup.Count;
                        break;
                    }

                    row = PhysicalRow.FromTuple((RowId?[])_probeTuple.Clone(), _orderToken++);
                    return PullStatus.Row;
                }

                // Finished scanning _rightGroup for current _leftTuple.
                RowId?[]? unmatchedLeft = !_leftMatchedInGroup && _joinKind is LogicalJoinKind.Left or LogicalJoinKind.Anti
                    ? (RowId?[])_leftTuple.Clone()
                    : null;

                if (!AdvanceLeftForGroup(context, out failure))
                {
                    row = default;
                    return PullStatus.Failure;
                }

                if (unmatchedLeft is not null)
                {
                    row = PhysicalRow.FromTuple(unmatchedLeft, _orderToken++);
                    return PullStatus.Row;
                }
                continue;
            }

            // 3. Handle end-of-stream on either side.
            if (_leftTuple is null && _rightTuple is null)
            {
                _eof = true;
                row = default;
                return PullStatus.End;
            }

            if (_leftTuple is null)
            {
                if (_joinKind == LogicalJoinKind.Right)
                {
                    RowId?[] emitRight = (RowId?[])_rightTuple!.Clone();
                    if (!AdvanceRight(context, out failure))
                    {
                        row = default;
                        return PullStatus.Failure;
                    }
                    row = PhysicalRow.FromTuple(emitRight, _orderToken++);
                    return PullStatus.Row;
                }
                _eof = true;
                row = default;
                return PullStatus.End;
            }

            if (_rightTuple is null)
            {
                if (_joinKind is LogicalJoinKind.Left or LogicalJoinKind.Anti)
                {
                    RowId?[] emitLeft = (RowId?[])_leftTuple.Clone();
                    if (!AdvanceLeft(context, out failure))
                    {
                        row = default;
                        return PullStatus.Failure;
                    }
                    row = PhysicalRow.FromTuple(emitLeft, _orderToken++);
                    return PullStatus.Row;
                }
                _eof = true;
                row = default;
                return PullStatus.End;
            }

            // 4. NULL keys never match in equi-join; advance whichever side carries a NULL key.
            if (HasAnyNull(_leftKeys))
            {
                RowId?[]? emitLeft = _joinKind is LogicalJoinKind.Left or LogicalJoinKind.Anti
                    ? (RowId?[])_leftTuple.Clone()
                    : null;
                if (!AdvanceLeft(context, out failure))
                {
                    row = default;
                    return PullStatus.Failure;
                }
                if (emitLeft is not null)
                {
                    row = PhysicalRow.FromTuple(emitLeft, _orderToken++);
                    return PullStatus.Row;
                }
                continue;
            }

            if (HasAnyNull(_rightKeys))
            {
                RowId?[]? emitRight = _joinKind == LogicalJoinKind.Right
                    ? (RowId?[])_rightTuple.Clone()
                    : null;
                if (!AdvanceRight(context, out failure))
                {
                    row = default;
                    return PullStatus.Failure;
                }
                if (emitRight is not null)
                {
                    row = PhysicalRow.FromTuple(emitRight, _orderToken++);
                    return PullStatus.Row;
                }
                continue;
            }

            // 5. Compare ordered keys (honoring ascending/descending sort direction per key column).
            if (!TryCompareOrderedKeys(_leftKeys, _rightKeys, out int cmp, out failure))
            {
                row = default;
                return PullStatus.Failure;
            }

            if (cmp < 0)
            {
                RowId?[]? emitLeft = _joinKind is LogicalJoinKind.Left or LogicalJoinKind.Anti
                    ? (RowId?[])_leftTuple.Clone()
                    : null;
                if (!AdvanceLeft(context, out failure))
                {
                    row = default;
                    return PullStatus.Failure;
                }
                if (emitLeft is not null)
                {
                    row = PhysicalRow.FromTuple(emitLeft, _orderToken++);
                    return PullStatus.Row;
                }
                continue;
            }

            if (cmp > 0)
            {
                RowId?[]? emitRight = _joinKind == LogicalJoinKind.Right
                    ? (RowId?[])_rightTuple.Clone()
                    : null;
                if (!AdvanceRight(context, out failure))
                {
                    row = default;
                    return PullStatus.Failure;
                }
                if (emitRight is not null)
                {
                    row = PhysicalRow.FromTuple(emitRight, _orderToken++);
                    return PullStatus.Row;
                }
                continue;
            }

            // 6. Keys match! Buffer the contiguous right duplicate-key group once and replay against all matching left rows.
            ClearRightGroup();
            for (int k = 0; k < _groupKeys.Length; k++)
            {
                _groupKeys[k] = SelectValues.Copy(_rightKeys[k]);
            }
            _rightGroup.Add(_rightTuple);
            _rightGroupMatched.Add(false);
            _rightTuple = null;

            while (true)
            {
                if (!AdvanceRight(context, out failure))
                {
                    row = default;
                    return PullStatus.Failure;
                }
                if (_rightTuple is null || HasAnyNull(_rightKeys))
                {
                    break;
                }
                if (!TryCompareOrderedKeys(_groupKeys, _rightKeys, out int gCmp, out failure))
                {
                    row = default;
                    return PullStatus.Failure;
                }
                if (gCmp != 0)
                {
                    break;
                }
                _rightGroup.Add(_rightTuple);
                _rightGroupMatched.Add(false);
                _rightTuple = null;
            }

            _hasGroup = true;
            _replayIndex = 0;
            _leftMatchedInGroup = false;
        }
    }

    private bool AdvanceLeftForGroup(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        if (!AdvanceLeft(context, out failure))
        {
            return false;
        }
        if (_leftTuple is not null && !HasAnyNull(_leftKeys))
        {
            if (!TryCompareOrderedKeys(_leftKeys, _groupKeys, out int cmp, out failure))
            {
                return false;
            }
            if (cmp == 0)
            {
                _replayIndex = 0;
                _leftMatchedInGroup = false;
                return true;
            }
        }

        // Left moved past _groupKeys: finalize the right duplicate group.
        _hasGroup = false;
        if (_joinKind == LogicalJoinKind.Right)
        {
            _emittingUnmatchedRightGroup = true;
            _unmatchedRightEmitIndex = 0;
        }
        else
        {
            ClearRightGroup();
        }
        return true;
    }

    private bool AdvanceLeft(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        Family3ExecutionHelpers.ClearOwnedKeyBuf(_leftKeys, _leftOwned, _leftKeys.Length);
        _leftTuple = null;
        PullStatus st = _leftInput.PullNext(context, out PhysicalRow phys, out failure);
        if (st == PullStatus.Failure)
        {
            return false;
        }
        if (st == PullStatus.End)
        {
            return true;
        }
        _leftTuple = Family3ExecutionHelpers.MaterializeTupleCopy(in phys, _leftSingleSlot, _totalSources);
        for (int k = 0; k < _keyPairs.Count; k++)
        {
            if (!Family3ExecutionHelpers.TryReadJoinEndpointVariant(
                _readers,
                _joinedDerived,
                _leftTuple,
                _keyPairs[k].Outer,
                _keyPairs[k].Inner.KnownNativeType,
                ref _seenTypeMasks[k],
                out _leftKeys[k],
                out _leftOwned[k]))
            {
                Family3ExecutionHelpers.ClearOwnedKeyBuf(_leftKeys, _leftOwned, k);
                _needsFallback = true;
                failure = SqlFailure.Open(SqlPhase.Open, "MergeJoin.FallbackRequired", "runtime key type incompatible with MergeJoinOp");
                return false;
            }
        }
        return true;
    }

    private bool AdvanceRight(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        Family3ExecutionHelpers.ClearOwnedKeyBuf(_rightKeys, _rightOwned, _rightKeys.Length);
        _rightTuple = null;
        PullStatus st = _rightInput.PullNext(context, out PhysicalRow phys, out failure);
        if (st == PullStatus.Failure)
        {
            return false;
        }
        if (st == PullStatus.End)
        {
            return true;
        }
        _rightTuple = Family3ExecutionHelpers.MaterializeTupleCopy(in phys, _rightSingleSlot, _totalSources);
        for (int k = 0; k < _keyPairs.Count; k++)
        {
            if (!Family3ExecutionHelpers.TryReadJoinEndpointVariant(
                _readers,
                _joinedDerived,
                _rightTuple,
                _keyPairs[k].Inner,
                _keyPairs[k].Outer.KnownNativeType,
                ref _seenTypeMasks[k],
                out _rightKeys[k],
                out _rightOwned[k]))
            {
                Family3ExecutionHelpers.ClearOwnedKeyBuf(_rightKeys, _rightOwned, k);
                _needsFallback = true;
                failure = SqlFailure.Open(SqlPhase.Open, "MergeJoin.FallbackRequired", "runtime key type incompatible with MergeJoinOp");
                return false;
            }
        }
        return true;
    }

    private bool TryCompareOrderedKeys(
        ReadOnlySpan<NativeVariant> a,
        ReadOnlySpan<NativeVariant> b,
        out int cmp,
        out SqlFailure? failure)
    {
        cmp = 0;
        failure = null;
        if (_comparer.Columns is { Count: > 0 } cols && cols.Count == _keyPairs.Count)
        {
            // SqlKeyComparer.TryCompare honors SqlKeyColumnSpec.Descending directly when matching _keyDescending.
            bool specsMatchDir = true;
            for (int k = 0; k < cols.Count; k++)
            {
                if (cols[k].Descending != _keyDescending[k])
                {
                    specsMatchDir = false;
                    break;
                }
            }
            if (specsMatchDir)
            {
                if (_comparer.TryCompare(a, b, out cmp, out failure))
                {
                    return true;
                }
                if (failure is { IsNotModelled: true, NotModelled: "NotModelled.MixedOrderTypes" })
                {
                    _needsFallback = true;
                    failure = SqlFailure.Open(SqlPhase.Open, "MergeJoin.FallbackRequired", "runtime key comparison incompatible with MergeJoinOp");
                }
                return false;
            }
        }
        for (int k = 0; k < _keyPairs.Count; k++)
        {
            bool isGuid = _comparer.Columns is { Count: > 0 } cList && k < cList.Count && cList[k].IsGuid;
            bool ok = isGuid
                ? RelationalOrder.TryCompareGuid(a[k], b[k], out int c)
                : RelationalOrder.TryCompare(a[k], b[k], _comparer.Collation, out c);
            if (!ok)
            {
                _needsFallback = true;
                failure = SqlFailure.Open(SqlPhase.Open, "MergeJoin.FallbackRequired", "runtime key comparison incompatible with MergeJoinOp");
                return false;
            }
            if (c != 0)
            {
                cmp = _keyDescending[k] ? -c : c;
                return true;
            }
        }
        return true;
    }

    private static bool HasAnyNull(NativeVariant[] keys)
    {
        for (int i = 0; i < keys.Length; i++)
        {
            if (keys[i].Vt is (ushort)VarType.Null or (ushort)VarType.Empty)
            {
                return true;
            }
        }
        return false;
    }

    private void MergeIntoProbe(RowId?[] left, RowId?[] right)
    {
        for (int s = 0; s < _totalSources; s++)
        {
            _probeTuple[s] = left[s] ?? right[s];
        }
    }

    private void ClearRightGroup()
    {
        _rightGroup.Clear();
        _rightGroupMatched.Clear();
        for (int i = 0; i < _groupKeys.Length; i++)
        {
            SelectValues.Clear(ref _groupKeys[i]);
        }
        _hasGroup = false;
        _replayIndex = 0;
    }

    private void ClearBuffers()
    {
        Family3ExecutionHelpers.ClearOwnedKeyBuf(_leftKeys, _leftOwned, _leftKeys.Length);
        Family3ExecutionHelpers.ClearOwnedKeyBuf(_rightKeys, _rightOwned, _rightKeys.Length);
        ClearRightGroup();
        _leftTuple = null;
        _rightTuple = null;
        _emittingUnmatchedRightGroup = false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ClearBuffers();
        _leftInput.Dispose();
        _rightInput.Dispose();
    }
}
