using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Spill;
using CalcDb.Values;

namespace CalcDb.Sql.Execution;

/// <summary>
/// Live pipelined/spillable Family 3 <see cref="IPhysicalOperator"/> wrapping <see cref="Planning.GraceHashJoinOp"/>
/// (with 64 KiB <c>ArrayPool&lt;byte&gt;</c> buffered temp partitions, recursive salted re-partitioning, and
/// <see cref="ExternalMergeSort"/> skew fallback; Book v1.3 II-11 §§4, 19, 33, Master Plan §5.3, Wave R7).
/// <para>
/// Respects <see cref="DpccpJoinEnumerator"/>'s cost-chosen build side <b>plus a runtime build-side safety check</b>
/// when both input counts (or a derived input's actual materialized row count) are known at <see cref="Open"/>,
/// building on the smaller side while preserving exact <c>INNER</c>/<c>LEFT</c>/<c>RIGHT</c>/<c>SEMI</c>/<c>ANTI</c>
/// (including 3VL <c>NullAwareAnti</c>) semantics and <b>ZERO <c>PairBudget</c> cap</b>.
/// </para>
/// </summary>
public sealed class GraceHashJoinOperator : IPhysicalOperator
{
    private readonly IPhysicalOperator _leftInput;
    private readonly IPhysicalOperator _rightInput;
    private readonly LogicalJoinKind _joinKind;
    private readonly bool _nullAwareAnti;
    private readonly bool _preferredBuildRight;
    private readonly IReadOnlyList<PureEquiJoinKeyPair> _keyPairs;
    private readonly SqlKeyComparer _comparer;
    private readonly int _totalSources;
    private readonly int[] _leftSlots;
    private readonly int[] _rightSlots;
    private readonly int _leftSingleSlot;
    private readonly int _rightSingleSlot;
    private readonly RowReader?[] _readers;
    private readonly List<NativeVariant[]>?[]? _joinedDerived;
    private readonly JoinTuplePredicate? _residualPredicate;

    private GraceHashJoinOp? _grace;
    private SqlExecutionBudget? _activeBudget;
    private IPhysicalOperator _probeInput = null!;
    private int[] _buildSlots = [];
    private int[] _probeSlots = [];
    private int _probeSingleSlot;
    private bool _builtRight;
    private bool _swapSides;
    private bool _probeInputExhausted;
    private bool _finishProbeDone;
    private bool _eof;
    private bool _needsFallback;
    private bool _disposed;

    private readonly Queue<RowId?[]> _pendingEmits = new();
    private NativeVariant[] _keyBuf = [];
    private bool[] _keyOwned = [];
    private uint[] _seenTypeMasks = [];
    private NativeVariant[] _probePayloadBuf = [];
    private readonly RowId?[] _buildTupleScratch;
    private readonly RowId?[] _probeTupleScratch;
    private readonly Func<GraceJoinMatch, SqlFailure?> _onGraceMatch;
    private long _probeOrderToken;
    private long _emitOrderToken;
    private long _buildRowCount;
    private long _probeRowCount;

    internal GraceHashJoinOperator(
        PhysicalPlanNode metadata,
        IPhysicalOperator leftInput,
        IPhysicalOperator rightInput,
        LogicalJoinKind joinKind,
        IReadOnlyList<PureEquiJoinKeyPair> keyPairs,
        SqlKeyComparer comparer,
        int totalSources,
        int[] leftSlots,
        int[] rightSlots,
        RowReader?[] readers,
        List<NativeVariant[]>?[]? joinedDerived = null,
        int leftSingleSlot = -1,
        int rightSingleSlot = -1,
        bool preferredBuildRight = true,
        bool nullAwareAnti = false,
        JoinTuplePredicate? residualPredicate = null)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(leftInput);
        ArgumentNullException.ThrowIfNull(rightInput);
        ArgumentNullException.ThrowIfNull(keyPairs);
        ArgumentNullException.ThrowIfNull(comparer);
        ArgumentNullException.ThrowIfNull(leftSlots);
        ArgumentNullException.ThrowIfNull(rightSlots);
        ArgumentNullException.ThrowIfNull(readers);
        if (keyPairs.Count == 0)
        {
            throw new ArgumentException("GraceHashJoinOperator requires at least one equi-join key pair.", nameof(keyPairs));
        }
        if (residualPredicate is not null && joinKind != LogicalJoinKind.Inner)
        {
            throw new ArgumentException("GraceHashJoinOperator residualPredicate is only valid for INNER joins.", nameof(residualPredicate));
        }

        Metadata = metadata;
        _leftInput = leftInput;
        _rightInput = rightInput;
        _joinKind = joinKind;
        _nullAwareAnti = nullAwareAnti;
        _preferredBuildRight = preferredBuildRight;
        _keyPairs = keyPairs;
        _comparer = comparer;
        _totalSources = Math.Max(1, totalSources);
        _leftSlots = leftSlots;
        _rightSlots = rightSlots;
        _readers = readers;
        _joinedDerived = joinedDerived;
        _leftSingleSlot = leftSingleSlot;
        _rightSingleSlot = rightSingleSlot;
        _residualPredicate = residualPredicate;
        _buildTupleScratch = new RowId?[_totalSources];
        _probeTupleScratch = new RowId?[_totalSources];
        _onGraceMatch = OnGraceMatch;
    }

    public PhysicalPlanNode Metadata { get; }

    public bool BuiltOnRight => _builtRight;
    public bool DidSpill => _grace?.DidSpill ?? false;
    public bool UsedSortMergeFallback => _grace?.UsedSortMergeFallback ?? false;
    public long SpillTempWriteBytes => _grace?.SpillTempWriteBytes ?? 0;
    public long SpillTempReadBytes => _grace?.SpillTempReadBytes ?? 0;
    public int SpillPartitionCount => _grace?.SpillPartitionCount ?? 0;
    public long PeakOwnerBytes => _activeBudget?.PeakOrdinaryUsedBytes ?? 0;
    public long BuildRowCount => _buildRowCount;
    public long ProbeRowCount => _probeRowCount;
    public bool NeedsScalarFallback => _needsFallback;

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(context);
        failure = null;
        ResetState();

        if (!_leftInput.Open(context, out failure) || !_rightInput.Open(context, out failure))
        {
            return false;
        }

        // Determine build side: honor cost-chosen _preferredBuildRight PLUS runtime smaller-side safety check!
        bool canSwap = _joinKind is LogicalJoinKind.Inner or LogicalJoinKind.Left or LogicalJoinKind.Right;
        bool buildRight = _joinKind switch
        {
            LogicalJoinKind.Semi or LogicalJoinKind.Anti => true,
            _ => _preferredBuildRight,
        };

        if (canSwap
            && TryGetEstimatedOrKnownRowCount(_leftInput, out long leftCount)
            && TryGetEstimatedOrKnownRowCount(_rightInput, out long rightCount))
        {
            // Runtime safety check: always build on the smaller side when counts are known!
            buildRight = rightCount <= leftCount;
        }

        _builtRight = buildRight;
        _swapSides = !buildRight;

        // Map (logical join kind, build side) to GraceHashJoinOp's convention where build=Right, probe=Left:
        // - INNER (either build side)            -> GraceHashJoinOp(Inner)
        // - LEFT, buildRight=true                -> GraceHashJoinOp(Left)  (preserves unmatched probe=Left)
        // - LEFT, buildRight=false (build Left)  -> GraceHashJoinOp(Right) (preserves unmatched build=Left!)
        // - RIGHT, buildRight=true (build Right) -> GraceHashJoinOp(Right) (preserves unmatched build=Right!)
        // - RIGHT, buildRight=false (build Left) -> GraceHashJoinOp(Left)  (preserves unmatched probe=Right!)
        // - SEMI / ANTI (always buildRight=true) -> GraceHashJoinOp(Semi / Anti, nullAwareAnti)
        LogicalJoinKind graceKind = _joinKind switch
        {
            LogicalJoinKind.Inner => LogicalJoinKind.Inner,
            LogicalJoinKind.Left => _swapSides ? LogicalJoinKind.Right : LogicalJoinKind.Left,
            LogicalJoinKind.Right => _swapSides ? LogicalJoinKind.Left : LogicalJoinKind.Right,
            LogicalJoinKind.Semi => LogicalJoinKind.Semi,
            LogicalJoinKind.Anti => LogicalJoinKind.Anti,
            _ => LogicalJoinKind.Inner,
        };

        IPhysicalOperator buildInput = _swapSides ? _leftInput : _rightInput;
        _probeInput = _swapSides ? _rightInput : _leftInput;
        _buildSlots = _swapSides ? _leftSlots : _rightSlots;
        _probeSlots = _swapSides ? _rightSlots : _leftSlots;
        int buildSingleSlot = _swapSides ? _leftSingleSlot : _rightSingleSlot;
        _probeSingleSlot = _swapSides ? _rightSingleSlot : _leftSingleSlot;

        SqlExecutionOptions? opts = context.ExecutionOptions;
        SqlExecutionBudget budget = opts?.Budget is not null
            ? opts.Budget
            : new SqlExecutionBudget(64L * 1024 * 1024, 64 * 1024);
        _activeBudget = budget;

        int keyCount = _keyPairs.Count;
        _keyBuf = new NativeVariant[keyCount];
        _keyOwned = new bool[keyCount];
        _seenTypeMasks = new uint[keyCount];
        var buildPayloadBuf = new NativeVariant[_buildSlots.Length];
        _probePayloadBuf = new NativeVariant[_probeSlots.Length];

        _grace = new GraceHashJoinOp(
            graceKind,
            _comparer,
            keyCount: keyCount,
            buildPayloadCount: _buildSlots.Length,
            probePayloadCount: _probeSlots.Length,
            budget,
            tempStore: opts?.TempStore ?? context.TempStore,
            options: opts,
            nullAwareAnti: _nullAwareAnti,
            tracker: opts?.PlanTracker ?? context.Tracker,
            operatorId: opts?.PlanTracker is not null ? opts.HashOperatorId : Metadata.OperatorId,
            cancellation: context.CancellationToken);

        // Build phase: drain ONLY the smaller build input into GraceHashJoinOp (spilling cleanly to 64 KiB partitions on overflow).
        long bToken = 0;
        int steps = 0;
        while (true)
        {
            if ((++steps & 4095) == 0 && context.CancellationToken.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                return false;
            }
            PullStatus bst = buildInput.PullNext(context, out PhysicalRow buildPhys, out failure);
            if (bst == PullStatus.Failure)
            {
                return false;
            }
            if (bst == PullStatus.End)
            {
                break;
            }

            Family3ExecutionHelpers.FillTupleScratch(in buildPhys, buildSingleSlot, _buildTupleScratch);
            for (int k = 0; k < keyCount; k++)
            {
                PureEquiJoinKeyEndpoint ep = _swapSides ? _keyPairs[k].Outer : _keyPairs[k].Inner;
                byte? otherKnown = _swapSides ? _keyPairs[k].Inner.KnownNativeType : _keyPairs[k].Outer.KnownNativeType;
                if (!Family3ExecutionHelpers.TryReadJoinEndpointVariant(
                    _readers,
                    _joinedDerived,
                    _buildTupleScratch,
                    ep,
                    otherKnown,
                    ref _seenTypeMasks[k],
                    out _keyBuf[k],
                    out _keyOwned[k]))
                {
                    Family3ExecutionHelpers.ClearOwnedKeyBuf(_keyBuf, _keyOwned, k);
                    _needsFallback = true;
                    failure = SqlFailure.Open(SqlPhase.Open, "GraceHash.FallbackRequired", "runtime build key incompatible with GraceHashJoinOperator");
                    return false;
                }
            }

            PackSlotPayloads(_buildTupleScratch, _buildSlots, buildPayloadBuf);
            bool ok = _grace.TryAddBuildRow(_keyBuf, buildPayloadBuf, orderToken: bToken, provenanceHandle: (uint)bToken, out failure);
            Family3ExecutionHelpers.ClearOwnedKeyBuf(_keyBuf, _keyOwned, keyCount);
            if (!ok)
            {
                return false;
            }
            bToken++;
        }

        _buildRowCount = bToken;
        if (!_grace.TryFinishBuild(out failure))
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

        GraceHashJoinOp grace = _grace!;
        int keyCount = _keyPairs.Count;
        int steps = 0;

        while (true)
        {
            if (_pendingEmits.Count > 0)
            {
                RowId?[] nextTuple = _pendingEmits.Dequeue();
                row = PhysicalRow.FromTuple(nextTuple, _emitOrderToken++);
                return PullStatus.Row;
            }

            if (_finishProbeDone)
            {
                _eof = true;
                row = default;
                return PullStatus.End;
            }

            if ((++steps & 4095) == 0 && context.CancellationToken.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                row = default;
                return PullStatus.Failure;
            }

            if (!_probeInputExhausted)
            {
                PullStatus pst = _probeInput.PullNext(context, out PhysicalRow probePhys, out failure);
                if (pst == PullStatus.Failure)
                {
                    row = default;
                    return PullStatus.Failure;
                }
                if (pst == PullStatus.End)
                {
                    _probeInputExhausted = true;
                    if (!grace.TryFinishProbe(_onGraceMatch, out failure))
                    {
                        row = default;
                        return PullStatus.Failure;
                    }
                    _finishProbeDone = true;
                    continue;
                }

                Family3ExecutionHelpers.FillTupleScratch(in probePhys, _probeSingleSlot, _probeTupleScratch);
                for (int k = 0; k < keyCount; k++)
                {
                    PureEquiJoinKeyEndpoint ep = _swapSides ? _keyPairs[k].Inner : _keyPairs[k].Outer;
                    byte? otherKnown = _swapSides ? _keyPairs[k].Outer.KnownNativeType : _keyPairs[k].Inner.KnownNativeType;
                    if (!Family3ExecutionHelpers.TryReadJoinEndpointVariant(
                        _readers,
                        _joinedDerived,
                        _probeTupleScratch,
                        ep,
                        otherKnown,
                        ref _seenTypeMasks[k],
                        out _keyBuf[k],
                        out _keyOwned[k]))
                    {
                        Family3ExecutionHelpers.ClearOwnedKeyBuf(_keyBuf, _keyOwned, k);
                        _needsFallback = true;
                        failure = SqlFailure.Open(SqlPhase.Open, "GraceHash.FallbackRequired", "runtime probe key incompatible with GraceHashJoinOperator");
                        row = default;
                        return PullStatus.Failure;
                    }
                }

                PackSlotPayloads(_probeTupleScratch, _probeSlots, _probePayloadBuf);
                long tok = _probeOrderToken++;
                _probeRowCount++;
                bool ok = grace.TryProbeRow(_keyBuf, _probePayloadBuf, orderToken: tok, provenanceHandle: (uint)tok, _onGraceMatch, out failure);
                Family3ExecutionHelpers.ClearOwnedKeyBuf(_keyBuf, _keyOwned, keyCount);
                if (!ok)
                {
                    row = default;
                    return PullStatus.Failure;
                }
            }
        }
    }

    private SqlFailure? OnGraceMatch(GraceJoinMatch m)
    {
        var tuple = new RowId?[_totalSources];
        if (m.HasLeft)
        {
            UnpackSlotPayloads(m.LeftPayload, _probeSlots, tuple);
        }
        if (m.HasRight)
        {
            UnpackSlotPayloads(m.RightPayload, _buildSlots, tuple);
        }
        if (_residualPredicate is not null && m.HasLeft && m.HasRight)
        {
            RowTest t = _residualPredicate(tuple, out SqlFailure? predFail);
            if (t == RowTest.Failed || predFail is not null)
            {
                return predFail ?? SqlFailure.Open(SqlPhase.Open, "NotModelled.OnFailure", "hash join residual predicate failed");
            }
            if (t != RowTest.Match)
            {
                return null;
            }
        }
        _pendingEmits.Enqueue(tuple);
        return null;
    }

    private static void PackSlotPayloads(RowId?[] tuple, int[] slots, NativeVariant[] dest)
    {
        for (int i = 0; i < slots.Length; i++)
        {
            RowId? rid = tuple[slots[i]];
            long packed = rid is { } r ? (((long)r.Page << 8) | r.Row) : -1L;
            dest[i] = new NativeVariant { Vt = (ushort)VarType.I8, Int64 = packed };
        }
    }

    private static void UnpackSlotPayloads(NativeVariant[] payload, int[] slots, RowId?[] dest)
    {
        for (int i = 0; i < slots.Length; i++)
        {
            long packed = payload[i].Int64;
            dest[slots[i]] = packed < 0 ? null : new RowId((uint)(packed >> 8), (byte)(packed & 0xFF));
        }
    }

    private static bool TryGetEstimatedOrKnownRowCount(IPhysicalOperator op, out long count)
    {
        if (op is IKnownRowCountOperator known && known.TryGetKnownRowCount(out count))
        {
            return true;
        }
        if (op.Metadata.Kind == PhysicalOperatorKind.TableScan && op.Metadata.EstimatedRows >= 0)
        {
            count = (long)Math.Round(op.Metadata.EstimatedRows);
            return true;
        }
        count = 0;
        return false;
    }

    private void ResetState()
    {
        _grace?.Dispose();
        _grace = null;
        _activeBudget = null;
        _pendingEmits.Clear();
        Family3ExecutionHelpers.ClearOwnedKeyBuf(_keyBuf, _keyOwned, _keyBuf.Length);
        _probeInputExhausted = false;
        _finishProbeDone = false;
        _eof = false;
        _needsFallback = false;
        _probeOrderToken = 0;
        _emitOrderToken = 0;
        _buildRowCount = 0;
        _probeRowCount = 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ResetState();
        _leftInput.Dispose();
        _rightInput.Dispose();
    }
}
