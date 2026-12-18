using System.Buffers.Binary;
using System.Runtime.InteropServices;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Sql.Spill;

/// <summary>
/// Exact accumulator state for one aggregate occurrence (II-11 §19, T-SQL-59). Preserves IEEE-754 bits, Currency
/// scaled longs, exact 96-bit Decimal sums/squares, retained Min/Max/First/Last values, and seen flag without rounding.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public struct SqlAggregateAccumulator : IDisposable
{
    public long Count { get; set; }
    public double Sum { get; set; }
    public double SumSquares { get; set; }
    public long Money { get; set; }
    public long MoneySquares { get; set; }
    public decimal DecimalSum { get; set; }
    public decimal DecimalSumSquares { get; set; }
    public NativeVariant Value { get; set; }
    public bool Seen { get; set; }
    public bool SpellingAmbiguous { get; set; }

    public SqlAggregateAccumulator Clone() => new()
    {
        Count = Count,
        Sum = Sum,
        SumSquares = SumSquares,
        Money = Money,
        MoneySquares = MoneySquares,
        DecimalSum = DecimalSum,
        DecimalSumSquares = DecimalSumSquares,
        Value = SelectValues.Copy(Value),
        Seen = Seen,
        SpellingAmbiguous = SpellingAmbiguous,
    };

    public void Dispose()
    {
        NativeVariant v = Value;
        Value = default;
        SelectValues.Clear(ref v);
    }
}

/// <summary>Complete evictable state for one group across all aggregate cells (II-11 §19, T-SQL-59).</summary>
public sealed class AggregateGroupState : IDisposable
{
    public AggregateGroupState(
        NativeVariant[] keys,
        SqlAggregateAccumulator[] accumulators,
        ulong stateVersion,
        uint descriptorVersion,
        int completedCellCount,
        long orderToken)
    {
        Keys = keys;
        Accumulators = accumulators;
        StateVersion = stateVersion;
        DescriptorVersion = descriptorVersion;
        CompletedCellCount = completedCellCount;
        OrderToken = orderToken;
    }

    public NativeVariant[] Keys { get; }

    public SqlAggregateAccumulator[] Accumulators { get; }

    public ulong StateVersion { get; set; }

    public uint DescriptorVersion { get; }

    /// <summary>Number of aggregate cells accepted on the most recent row update (0..Accumulators.Length).</summary>
    public int CompletedCellCount { get; set; }

    public long OrderToken { get; }

    public void Dispose()
    {
        for (int i = 0; i < Keys.Length; i++)
        {
            SelectValues.Clear(ref Keys[i]);
        }
        for (int i = 0; i < Accumulators.Length; i++)
        {
            Accumulators[i].Dispose();
        }
    }
}

/// <summary>
/// Canonical binary codec for <see cref="AggregateGroupState"/> (II-11 §19, T-SQL-59).
/// Stores descriptor version, state version, per-cell step progress, exact accumulator bits, and group keys +
/// retained Min/Max/First/Last values via <see cref="TempRecordCodec"/>.
/// </summary>
public static class AggregateStateCodec
{
    public const int EnvelopeHeaderBytes = 24;
    public const int FixedAccumulatorBytes = 69;

    public static bool TryEncode(
        AggregateGroupState state,
        uint keyDescriptorId,
        List<byte> destination,
        out SqlFailure? failure,
        TempCodecContext? context = null,
        CancellationToken cancellation = default)
    {
        failure = null;
        int keyCount = state.Keys.Length;
        int aggCount = state.Accumulators.Length;
        if (keyCount > ushort.MaxValue || aggCount > ushort.MaxValue)
        {
            failure = SqlFailure.TempWork(
                SqlPhase.Open,
                "TempWork.TooManyCells",
                $"aggregate state arity ({keyCount}, {aggCount}) exceeds ushort.MaxValue");
            return false;
        }
        if (state.CompletedCellCount < 0 || state.CompletedCellCount > aggCount)
        {
            failure = SqlFailure.TempWork(
                SqlPhase.Open,
                "TempWork.InvalidCellProgress",
                $"completedCellCount {state.CompletedCellCount} outside [0, {aggCount}]");
            return false;
        }

        int maxFrame = context?.MaxRecordFrameBytes ?? TempCodecContext.DefaultMaxRecordFrameBytes;
        ulong prefixBytes = (ulong)EnvelopeHeaderBytes + ((ulong)aggCount * FixedAccumulatorBytes);
        ulong minTotalBytes = prefixBytes + TempRecordCodec.HeaderBytes;
        if (minTotalBytes > (ulong)maxFrame)
        {
            failure = SqlFailure.ResourceExceeded(
                SqlPhase.Open,
                "Resource.TempRecordFrameTooLarge",
                $"encoded aggregate state minimum length {minTotalBytes} exceeds limit {maxFrame}");
            return false;
        }

        int startPos = destination.Count;
        Span<byte> env = AppendSpan(destination, EnvelopeHeaderBytes);
        env.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(env[4..], state.DescriptorVersion);
        BinaryPrimitives.WriteUInt64LittleEndian(env[8..], state.StateVersion);
        BinaryPrimitives.WriteInt32LittleEndian(env[16..], state.CompletedCellCount);
        BinaryPrimitives.WriteUInt16LittleEndian(env[20..], (ushort)keyCount);
        BinaryPrimitives.WriteUInt16LittleEndian(env[22..], (ushort)aggCount);

        // Write fixed numeric accumulator array (69 bytes per accumulator).
        if (aggCount > 0)
        {
            Span<byte> accBytes = AppendSpan(destination, checked(aggCount * FixedAccumulatorBytes));
            for (int a = 0; a < aggCount; a++)
            {
                ref readonly SqlAggregateAccumulator acc = ref state.Accumulators[a];
                Span<byte> slot = accBytes.Slice(a * FixedAccumulatorBytes, FixedAccumulatorBytes);
                BinaryPrimitives.WriteInt64LittleEndian(slot[0..], acc.Count);
                BinaryPrimitives.WriteInt64LittleEndian(slot[8..], BitConverter.DoubleToInt64Bits(acc.Sum));
                BinaryPrimitives.WriteInt64LittleEndian(slot[16..], BitConverter.DoubleToInt64Bits(acc.SumSquares));
                BinaryPrimitives.WriteInt64LittleEndian(slot[24..], acc.Money);
                BinaryPrimitives.WriteInt64LittleEndian(slot[32..], acc.MoneySquares);
                WriteDecimal(slot[40..], acc.DecimalSum);
                WriteDecimal(slot[54..], acc.DecimalSumSquares);
                slot[68] = (byte)((acc.Seen ? 1 : 0) | (acc.SpellingAmbiguous ? 2 : 0));
            }
        }

        // Write group keys + retained aggregate Value variants using TempRecordCodec with the remaining frame budget
        // so any frame overflow unwinds registered TempOwnerHandles and COM refcounts atomically (Gate 4 F-1).
        var variants = new NativeVariant[keyCount + aggCount];
        state.Keys.CopyTo(variants, 0);
        for (int a = 0; a < aggCount; a++)
        {
            variants[keyCount + a] = state.Accumulators[a].Value;
        }
        int remainingFrameBudget = maxFrame - (int)prefixBytes;
        if (!TempRecordCodec.TryEncodeCore(
                variants,
                state.OrderToken,
                provenanceHandle: state.DescriptorVersion,
                keyDescriptorId,
                flags: 0,
                destination,
                remainingFrameBudget,
                out failure,
                context,
                cancellation))
        {
            CollectionsMarshal.SetCount(destination, startPos);
            return false;
        }

        uint totalBytes = checked((uint)(destination.Count - startPos));
        if (totalBytes > (uint)maxFrame)
        {
            CollectionsMarshal.SetCount(destination, startPos);
            failure = SqlFailure.ResourceExceeded(
                SqlPhase.Open,
                "Resource.TempRecordFrameTooLarge",
                $"encoded aggregate state length {totalBytes} exceeds limit {maxFrame}");
            return false;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(CollectionsMarshal.AsSpan(destination)[startPos..], totalBytes);
        return true;
    }

    public static bool TryDecode(
        ReadOnlySpan<byte> frame,
        uint expectedDescriptorVersion,
        uint expectedKeyDescriptorId,
        int expectedKeyCount,
        int expectedAggCount,
        out AggregateGroupState? state,
        out int bytesConsumed,
        out SqlFailure? failure,
        TempCodecContext? context = null)
    {
        state = null;
        bytesConsumed = 0;
        failure = null;

        int maxFrame = context?.MaxRecordFrameBytes ?? (16 * 1024 * 1024);
        if (frame.Length < EnvelopeHeaderBytes)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.TruncatedAggregateEnvelope", "aggregate state envelope truncated");
            return false;
        }

        uint totalBytes = BinaryPrimitives.ReadUInt32LittleEndian(frame[0..]);
        uint descVersion = BinaryPrimitives.ReadUInt32LittleEndian(frame[4..]);
        ulong stateVersion = BinaryPrimitives.ReadUInt64LittleEndian(frame[8..]);
        int completedCells = BinaryPrimitives.ReadInt32LittleEndian(frame[16..]);
        ushort keyCount = BinaryPrimitives.ReadUInt16LittleEndian(frame[20..]);
        ushort aggCount = BinaryPrimitives.ReadUInt16LittleEndian(frame[22..]);

        if (totalBytes < EnvelopeHeaderBytes || totalBytes > (uint)maxFrame || totalBytes > (uint)frame.Length)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.InvalidAggregateEnvelopeLength", $"aggregate state length {totalBytes} invalid");
            return false;
        }
        if (expectedDescriptorVersion != 0 && descVersion != expectedDescriptorVersion)
        {
            failure = SqlFailure.TempWork(
                SqlPhase.Open,
                "TempWork.AggregateDescriptorMismatch",
                $"aggregate descriptor version {descVersion} != expected {expectedDescriptorVersion}");
            return false;
        }
        if (keyCount != expectedKeyCount || aggCount != expectedAggCount)
        {
            failure = SqlFailure.TempWork(
                SqlPhase.Open,
                "TempWork.AggregateArityMismatch",
                $"aggregate state arity ({keyCount},{aggCount}) != expected ({expectedKeyCount},{expectedAggCount})");
            return false;
        }
        if (completedCells < 0 || completedCells > aggCount)
        {
            failure = SqlFailure.TempWork(
                SqlPhase.Open,
                "TempWork.InvalidCellProgress",
                $"completedCellCount {completedCells} outside [0, {aggCount}]");
            return false;
        }

        ulong accAreaBytes;
        try
        {
            accAreaBytes = checked((ulong)aggCount * FixedAccumulatorBytes);
            ulong minTotal = checked((ulong)EnvelopeHeaderBytes + accAreaBytes + TempRecordCodec.HeaderBytes);
            if (minTotal > totalBytes)
            {
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.TruncatedAggregatePayload", "aggregate state frame too short for accumulators and record");
                return false;
            }
        }
        catch (OverflowException)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.AggregateLengthOverflow", "aggregate accumulator byte sum overflow");
            return false;
        }

        int recordStart = EnvelopeHeaderBytes + (int)accAreaBytes;
        ReadOnlySpan<byte> accSpan = frame.Slice(EnvelopeHeaderBytes, (int)accAreaBytes);
        for (int a = 0; a < aggCount; a++)
        {
            ReadOnlySpan<byte> slot = accSpan.Slice(a * FixedAccumulatorBytes, FixedAccumulatorBytes);
            if (!IsValidDecimal(slot[40..]) || !IsValidDecimal(slot[54..]) || slot[68] > 1)
            {
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.CorruptAggregateAccumulator", $"corrupt Decimal or flag byte in aggregate slot {a}");
                return false;
            }
        }

        if (!TempRecordCodec.TryDecode(
                frame[recordStart..(int)totalBytes],
                out TempRecordHeader recHdr,
                out NativeVariant[] variants,
                out int recConsumed,
                out failure,
                expectedKeyDescriptorId: expectedKeyDescriptorId,
                expectedCellCount: keyCount + aggCount,
                context: context))
        {
            return false;
        }
        if (recordStart + recConsumed != (int)totalBytes)
        {
            for (int i = 0; i < variants.Length; i++)
            {
                SelectValues.Clear(ref variants[i]);
            }
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.AggregateFrameMismatch", "aggregate state record bytes did not match envelope total");
            return false;
        }

        var keys = new NativeVariant[keyCount];
        Array.Copy(variants, 0, keys, 0, keyCount);
        var accs = new SqlAggregateAccumulator[aggCount];
        for (int a = 0; a < aggCount; a++)
        {
            ReadOnlySpan<byte> slot = accSpan.Slice(a * FixedAccumulatorBytes, FixedAccumulatorBytes);
            accs[a] = new SqlAggregateAccumulator
            {
                Count = BinaryPrimitives.ReadInt64LittleEndian(slot[0..]),
                Sum = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(slot[8..])),
                SumSquares = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(slot[16..])),
                Money = BinaryPrimitives.ReadInt64LittleEndian(slot[24..]),
                MoneySquares = BinaryPrimitives.ReadInt64LittleEndian(slot[32..]),
                DecimalSum = ReadDecimal(slot[40..]),
                DecimalSumSquares = ReadDecimal(slot[54..]),
                Value = variants[keyCount + a],
                Seen = (slot[68] & 1) != 0,
                SpellingAmbiguous = (slot[68] & 2) != 0,
            };
        }

        state = new AggregateGroupState(keys, accs, stateVersion, descVersion, completedCells, recHdr.OrderToken);
        bytesConsumed = (int)totalBytes;
        return true;
    }

    private static Span<byte> AppendSpan(List<byte> destination, int byteCount)
    {
        int offset = destination.Count;
        CollectionsMarshal.SetCount(destination, checked(offset + byteCount));
        return CollectionsMarshal.AsSpan(destination).Slice(offset, byteCount);
    }

    private static void WriteDecimal(Span<byte> dest, decimal value)
    {
        DecimalValue dv = DecimalValue.FromDecimal(value);
        dest[0] = dv.Scale;
        dest[1] = dv.Negative ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32LittleEndian(dest[2..], dv.High32);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[6..], dv.Low64);
    }

    private static bool IsValidDecimal(ReadOnlySpan<byte> src) =>
        src[0] <= TargetDeclarations.WindowsX64.Decimal.MaxScale && src[1] <= 1;

    private static decimal ReadDecimal(ReadOnlySpan<byte> src) =>
        new DecimalValue(
            src[0],
            src[1] == 1,
            BinaryPrimitives.ReadUInt32LittleEndian(src[2..]),
            BinaryPrimitives.ReadUInt64LittleEndian(src[6..])).ToDecimal();
}

/// <summary>
/// Frontier-preserving bounded aggregate state spill store (II-11 §19, Figure F-111, T-SQL-42, T-SQL-59).
/// Maintains a resident dirty map plus immutable sorted state runs, tracks per-group <see cref="AggregateGroupState.StateVersion"/>
/// and <see cref="AggregateGroupState.CompletedCellCount"/> across eviction/reload without replaying contributions,
/// compacts superseded runs without invoking Step/Finalize/host functions, and preserves global row demand order.
/// </summary>
public sealed class SpillableAggregateStore : IDisposable
{
    private const long ResidentGroupOverheadBytes = 48;
    private const long RunDirectoryEntryBytes = 32;

    private readonly SqlKeyComparer _comparer;
    private readonly int _keyCount;
    private readonly int _aggCount;
    private readonly uint _descriptorVersion;
    private readonly uint _keyDescriptorId;
    private readonly ulong _executionIncarnation;
    private readonly SqlExecutionBudget _budget;
    private readonly ISqlTempStore? _tempStore;
    private readonly SqlExecutionOptions _options;
    private readonly TempCodecContext _codecContext;
    private readonly CancellationToken _cancellation;

    private readonly List<ResidentEntry> _residentSorted = [];
    private readonly List<TempRunManifest> _runs = [];
    private readonly List<BudgetLease> _runDirLeases = [];
    private readonly SqlExecutionBudget.OperatorScope _operatorScope;
    private BudgetLease _cleanupLease;
    private long _nextGroupOrdinal;
    private ulong _nextStateVersion = 1;
    private long _maxObservedFrameBytes = AggregateStateCodec.EnvelopeHeaderBytes;
    private uint _nextRunId = 1;
    private bool _disposed;

    private struct ResidentEntry
    {
        public AggregateGroupState State;
        public BudgetLease Lease;
    }

    public SpillableAggregateStore(
        SqlKeyComparer comparer,
        int keyCount,
        int aggregateCount,
        SqlExecutionBudget budget,
        ISqlTempStore? tempStore,
        SqlExecutionOptions? options = null,
        uint descriptorVersion = 1,
        uint keyDescriptorId = 1,
        ulong executionIncarnation = 1,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(comparer);
        ArgumentNullException.ThrowIfNull(budget);
        if (keyCount < 0 || aggregateCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(keyCount));
        }
        _comparer = comparer;
        _keyCount = keyCount;
        _aggCount = aggregateCount;
        _descriptorVersion = descriptorVersion;
        _keyDescriptorId = keyDescriptorId;
        _executionIncarnation = executionIncarnation;
        _budget = budget;
        _tempStore = tempStore;
        _options = options ?? new SqlExecutionOptions { Budget = budget, TempStore = tempStore };
        _cancellation = cancellation;

        long reserveBytes = Math.Min(4096, budget.CleanupReserveBytes);
        _ = budget.TryReserve(BudgetAccount.CleanupReserve, reserveBytes, out _cleanupLease);
        _operatorScope = budget.RegisterOperator("SpillableAggregateStore");
        _codecContext = new TempCodecContext(
            tempStore,
            ownerTable: null,
            chunkThresholdBytes: _options.ChunkThresholdBytes,
            maxRecordFrameBytes: _options.MaxRecordFrameBytes);
    }

    public int ResidentGroupCount => _residentSorted.Count;

    public int SpilledRunCount => _runs.Count;

    public int EvictionCount { get; private set; }

    public int ReloadCount { get; private set; }

    public int CompactionCount { get; private set; }

    internal long MaxObservedFrameBytes => _maxObservedFrameBytes;

    /// <summary>
    /// Locate or initialize the group for <paramref name="groupKeys"/> in the resident dirty map, reloading from
    /// immutable state runs (selecting greatest accepted <see cref="AggregateGroupState.StateVersion"/>) if evicted.
    /// Evicts resident dirty states if budget requires before inserting or reloading.
    /// </summary>
    public bool TryGetOrCreateGroup(
        ReadOnlySpan<NativeVariant> groupKeys,
        out AggregateGroupState? group,
        out bool isNew,
        out SqlFailure? failure)
    {
        group = null;
        isNew = false;
        failure = null;
        if (_disposed)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.AggregateStoreDisposed", "aggregate store has been disposed");
            return false;
        }
        if (_cancellation.IsCancellationRequested)
        {
            failure = SettleOnCancel();
            return false;
        }
        if (groupKeys.Length != _keyCount)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.KeyArityMismatch", "group key count mismatch");
            return false;
        }

        // 1. Check resident dirty map first (holds latest StateVersion for any resident group).
        if (TryFindResidentIndex(groupKeys, out int resIdx, out int insertPos, out failure))
        {
            group = _residentSorted[resIdx].State;
            return true;
        }
        if (failure is not null)
        {
            return false;
        }

        // 2. Check immutable sorted state runs for greatest accepted StateVersion.
        // Evict resident dirty groups first if opening StateRunReader would exceed remaining ordinary budget.
        AggregateGroupState? reloaded = null;
        if (_runs.Count > 0)
        {
            if (_residentSorted.Count > 0 && _budget.OrdinaryRemainingBytes < _maxObservedFrameBytes)
            {
                if (!EvictResidentBatch(out failure))
                {
                    return false;
                }
                _ = TryFindResidentIndex(groupKeys, out _, out insertPos, out failure);
                if (failure is not null)
                {
                    return false;
                }
            }
            if (!TryLoadLatestFromRuns(groupKeys, out reloaded, out failure))
            {
                if (failure?.Kind == SqlFailureKind.ResourceLimit && _residentSorted.Count > 0)
                {
                    if (!EvictResidentBatch(out failure))
                    {
                        return false;
                    }
                    _ = TryFindResidentIndex(groupKeys, out _, out insertPos, out failure);
                    if (failure is not null)
                    {
                        return false;
                    }
                    if (!TryLoadLatestFromRuns(groupKeys, out reloaded, out failure))
                    {
                        return false;
                    }
                }
                else
                {
                    return false;
                }
            }
        }

        if (reloaded is not null)
        {
            ReloadCount++;
            isNew = false;
            group = reloaded;
        }
        else
        {
            isNew = true;
            var ownedKeys = new NativeVariant[_keyCount];
            for (int k = 0; k < _keyCount; k++)
            {
                ownedKeys[k] = SelectValues.Copy(groupKeys[k]);
            }
            var accs = new SqlAggregateAccumulator[_aggCount];
            group = new AggregateGroupState(ownedKeys, accs, stateVersion: 0, _descriptorVersion, completedCellCount: 0, _nextGroupOrdinal++);
        }

        long needBytes = EstimateGroupBytes(group);
        long requiredHeadroom = checked(needBytes + (2 * RunDirectoryEntryBytes));
        bool needEvict = _residentSorted.Count > 0 && _budget.OrdinaryRemainingBytes < requiredHeadroom;
        BudgetLease lease = default;
        if (needEvict || !_budget.TryReserve(BudgetAccount.OperatorState, needBytes, out lease))
        {
            if (_residentSorted.Count > 0)
            {
                if (!EvictResidentBatch(out failure))
                {
                    group.Dispose();
                    group = null;
                    return false;
                }
                if (!_budget.TryReserve(BudgetAccount.OperatorState, needBytes, out lease))
                {
                    group.Dispose();
                    group = null;
                    failure = SqlFailure.ResourceExceeded(
                        SqlPhase.Open,
                        "Resource.AggregateBudgetExceeded",
                        $"aggregate group state ({needBytes} bytes) exceeds ordinary execution budget");
                    return false;
                }
                // Recompute sorted insertion position after eviction cleared resident map.
                _ = TryFindResidentIndex(groupKeys, out _, out insertPos, out failure);
                if (failure is not null)
                {
                    _budget.Release(ref lease);
                    group.Dispose();
                    group = null;
                    return false;
                }
            }
            else
            {
                group.Dispose();
                group = null;
                failure = SqlFailure.ResourceExceeded(
                    SqlPhase.Open,
                    "Resource.AggregateBudgetExceeded",
                    $"aggregate group state ({needBytes} bytes) exceeds ordinary execution budget");
                return false;
            }
        }

        _residentSorted.Insert(insertPos, new ResidentEntry { State = group, Lease = lease });
        return true;
    }

    /// <summary>
    /// Record an accepted aggregate cell step on <paramref name="group"/>, updating per-cell progress and advancing
    /// <see cref="AggregateGroupState.StateVersion"/> and budget accounting.
    /// </summary>
    public bool TryCommitCellStep(
        AggregateGroupState group,
        int cellIndex,
        in SqlAggregateAccumulator updatedAccumulator,
        out SqlFailure? failure)
    {
        failure = null;
        if (_disposed)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.AggregateStoreDisposed", "aggregate store has been disposed");
            return false;
        }
        if ((uint)cellIndex >= (uint)_aggCount)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.InvalidAggregateCellIndex", $"cell index {cellIndex} out of bounds");
            return false;
        }

        // Resize resident group's budget charge BEFORE mutating Accumulators/CompletedCellCount/StateVersion
        // so failed reservations never leave partially mutated state or double-free ownership (Gate 4 F-1).
        for (int i = 0; i < _residentSorted.Count; i++)
        {
            if (ReferenceEquals(_residentSorted[i].State, group))
            {
                ResidentEntry re = _residentSorted[i];
                NativeVariant oldCellVal = group.Accumulators[cellIndex].Value;
                NativeVariant newCellVal = updatedAccumulator.Value;
                long oldCellBytes = TempRecordCodec.EstimateOwnedBytes(new ReadOnlySpan<NativeVariant>(in oldCellVal));
                long newCellBytes = TempRecordCodec.EstimateOwnedBytes(new ReadOnlySpan<NativeVariant>(in newCellVal));
                long updatedBytes = checked(EstimateGroupBytes(group) - oldCellBytes + newCellBytes);
                if (!_budget.TryResize(ref re.Lease, updatedBytes))
                {
                    // Evict OTHER resident groups first while preserving this active group.
                    if (_residentSorted.Count > 1 && EvictResidentBatch(out failure, pinnedGroup: group))
                    {
                        if (!_budget.TryResize(ref re.Lease, updatedBytes))
                        {
                            failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "Resource.AggregateBudgetExceeded", "aggregate group value growth exceeds budget");
                            return false;
                        }
                    }
                    else
                    {
                        failure ??= SqlFailure.ResourceExceeded(SqlPhase.Open, "Resource.AggregateBudgetExceeded", "aggregate group value growth exceeds budget");
                        return false;
                    }
                }
                for (int j = 0; j < _residentSorted.Count; j++)
                {
                    if (ReferenceEquals(_residentSorted[j].State, group))
                    {
                        _residentSorted[j] = re;
                        break;
                    }
                }
                break;
            }
        }

        // I-02 / II-11 §19 / T-SQL-59 (BUG-CRB-015): release any superseded distinct owned value before overwriting.
        NativeVariant existingCellVal = group.Accumulators[cellIndex].Value;
        if (existingCellVal.Pointer != 0
            && (existingCellVal.Vt != updatedAccumulator.Value.Vt || existingCellVal.Pointer != updatedAccumulator.Value.Pointer))
        {
            SelectValues.Clear(ref existingCellVal);
        }

        group.Accumulators[cellIndex] = updatedAccumulator;
        group.CompletedCellCount = cellIndex + 1;
        group.StateVersion = _nextStateVersion++;
        return true;
    }

    /// <summary>Evict resident dirty groups to an immutable sorted state run without replaying contributions (T-SQL-59).</summary>
    public bool EvictAllResident(out SqlFailure? failure) => EvictResidentBatch(out failure);

    /// <summary>
    /// Re-sort resident groups in place after a runtime fallback from composite <see cref="IndexKeys"/> comparison to
    /// per-column <see cref="RelationalOrder"/> comparison (matching resident <c>TryResortGroupsRelational</c>).
    /// </summary>
    internal bool TryResortResidentAfterComparerFallback(out SqlFailure? failure)
    {
        failure = null;
        for (int i = 1; i < _residentSorted.Count; i++)
        {
            ResidentEntry cur = _residentSorted[i];
            int j = i - 1;
            while (j >= 0)
            {
                if (!_comparer.TryCompare(cur.State.Keys, _residentSorted[j].State.Keys, out int cmp, out failure))
                {
                    _residentSorted[j + 1] = cur;
                    return false;
                }
                if (cmp >= 0)
                {
                    break;
                }
                _residentSorted[j + 1] = _residentSorted[j];
                j--;
            }
            _residentSorted[j + 1] = cur;
        }
        return true;
    }

    /// <summary>
    /// Import an already-accumulated group state into this store without replaying aggregate <c>Step</c> calls
    /// (used when transitioning from composite to relational ordering after runs have already spilled).
    /// </summary>
    internal bool TryImportGroupState(AggregateGroupState sourceGroup, out SqlFailure? failure)
    {
        failure = null;
        if (_disposed)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.AggregateStoreDisposed", "aggregate store has been disposed");
            return false;
        }
        if (TryFindResidentIndex(sourceGroup.Keys, out _, out int insertPos, out failure))
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.DuplicateImportGroup", "duplicate group key during aggregate store fallback transfer");
            return false;
        }
        if (failure is not null)
        {
            return false;
        }

        var clonedKeys = new NativeVariant[_keyCount];
        for (int k = 0; k < _keyCount; k++)
        {
            clonedKeys[k] = SelectValues.Copy(sourceGroup.Keys[k]);
        }
        var clonedAccs = new SqlAggregateAccumulator[_aggCount];
        for (int a = 0; a < _aggCount; a++)
        {
            clonedAccs[a] = sourceGroup.Accumulators[a].Clone();
        }
        var imported = new AggregateGroupState(
            clonedKeys,
            clonedAccs,
            sourceGroup.StateVersion,
            sourceGroup.DescriptorVersion,
            sourceGroup.CompletedCellCount,
            sourceGroup.OrderToken);
        if (imported.StateVersion >= _nextStateVersion)
        {
            _nextStateVersion = imported.StateVersion + 1;
        }
        if (imported.OrderToken >= _nextGroupOrdinal)
        {
            _nextGroupOrdinal = imported.OrderToken + 1;
        }

        long needBytes = EstimateGroupBytes(imported);
        long requiredHeadroom = checked(needBytes + (2 * RunDirectoryEntryBytes));
        bool needEvict = _residentSorted.Count > 0 && _budget.OrdinaryRemainingBytes < requiredHeadroom;
        BudgetLease lease = default;
        if (needEvict || !_budget.TryReserve(BudgetAccount.OperatorState, needBytes, out lease))
        {
            if (_residentSorted.Count > 0)
            {
                if (!EvictResidentBatch(out failure))
                {
                    imported.Dispose();
                    return false;
                }
                if (!_budget.TryReserve(BudgetAccount.OperatorState, needBytes, out lease))
                {
                    imported.Dispose();
                    failure = SqlFailure.ResourceExceeded(
                        SqlPhase.Open,
                        "Resource.AggregateBudgetExceeded",
                        $"aggregate group state ({needBytes} bytes) exceeds ordinary execution budget");
                    return false;
                }
                _ = TryFindResidentIndex(imported.Keys, out _, out insertPos, out failure);
                if (failure is not null)
                {
                    _budget.Release(ref lease);
                    imported.Dispose();
                    return false;
                }
            }
            else
            {
                imported.Dispose();
                failure = SqlFailure.ResourceExceeded(
                    SqlPhase.Open,
                    "Resource.AggregateBudgetExceeded",
                    $"aggregate group state ({needBytes} bytes) exceeds ordinary execution budget");
                return false;
            }
        }

        _residentSorted.Insert(insertPos, new ResidentEntry { State = imported, Lease = lease });
        return true;
    }

    private bool EvictResidentBatch(out SqlFailure? failure, AggregateGroupState? pinnedGroup = null)
    {
        failure = null;
        if (_tempStore is null)
        {
            failure = SqlFailure.ResourceExceeded(
                SqlPhase.Open,
                "Resource.NoTempStoreForAggregateSpill",
                "aggregate state budget reached and no ISqlTempStore was provided");
            return false;
        }

        var toEvict = new List<ResidentEntry>(_residentSorted.Count);
        ResidentEntry? keptPinned = null;
        foreach (ResidentEntry entry in _residentSorted)
        {
            if (ReferenceEquals(entry.State, pinnedGroup))
            {
                keptPinned = entry;
            }
            else
            {
                toEvict.Add(entry);
            }
        }
        if (toEvict.Count == 0)
        {
            return true;
        }

        if (!_budget.TryReserve(BudgetAccount.ResidentDirectories, RunDirectoryEntryBytes, out BudgetLease dirLease))
        {
            if (_runs.Count >= 2 && TryCompactRuns(out _))
            {
                if (!_budget.TryReserve(BudgetAccount.ResidentDirectories, RunDirectoryEntryBytes, out dirLease))
                {
                    failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "Resource.AggregateDirectoryBudget", "aggregate run directory budget exhausted");
                    return false;
                }
            }
            else
            {
                failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "Resource.AggregateDirectoryBudget", "aggregate run directory budget exhausted");
                return false;
            }
        }

        uint runId = _nextRunId++;
        TempFileOwner owner = _tempStore.RegisterFile($"agg-run-{runId}");
        var manifest = new TempRunManifest(runId, owner, TempRunKind.AggregateStateRun, _executionIncarnation, _keyDescriptorId, _descriptorVersion);
        if (!_tempStore.TryCreateFile(owner, out failure))
        {
            manifest.Abandon(_tempStore);
            _budget.Release(ref dirLease);
            return false;
        }

        var payloadBuf = new List<byte>(Math.Max(256, toEvict.Count * 96));
        for (int i = 0; i < toEvict.Count; i++)
        {
            int frameStart = payloadBuf.Count;
            if (!AggregateStateCodec.TryEncode(toEvict[i].State, _keyDescriptorId, payloadBuf, out failure, _codecContext, _cancellation))
            {
                manifest.Abandon(_tempStore);
                _budget.Release(ref dirLease);
                return false;
            }
            long frameLen = payloadBuf.Count - frameStart;
            if (frameLen > _maxObservedFrameBytes)
            {
                _maxObservedFrameBytes = frameLen;
            }
        }

        byte[] payloadBytes = [.. payloadBuf];
        ulong payloadStart = TempRunHeader.HeaderBytes;
        if (!TempStoreIo.TryWriteExact(_tempStore, owner, payloadStart, payloadBytes, _cancellation, out failure))
        {
            manifest.Abandon(_tempStore);
            _budget.Release(ref dirLease);
            return false;
        }
        ulong payloadEnd = checked(payloadStart + (ulong)payloadBytes.Length);
        uint payloadCrc = TempCrc32.Compute(payloadBytes);
        var hdr = new TempRunHeader(
            TempRunHeader.ExpectedMagic,
            TempRunHeader.ExpectedFormatVersion,
            TempRecordCodec.CodecVersion,
            TempRunKind.AggregateStateRun,
            _keyDescriptorId,
            _executionIncarnation,
            runId,
            _descriptorVersion,
            (ulong)toEvict.Count,
            payloadStart,
            payloadEnd,
            payloadCrc,
            0);
        byte[] hdrBytes = new byte[TempRunHeader.HeaderBytes];
        hdr.Write(hdrBytes);
        if (!TempStoreIo.TryWriteExact(_tempStore, owner, 0, hdrBytes, _cancellation, out failure))
        {
            manifest.Abandon(_tempStore);
            _budget.Release(ref dirLease);
            return false;
        }

        manifest.Publish((ulong)toEvict.Count, payloadStart, payloadEnd, payloadCrc);
        _runs.Add(manifest);
        _runDirLeases.Add(dirLease);
        EvictionCount++;

        // Retire evicted resident entries ONLY after the run is published.
        _residentSorted.Clear();
        if (keptPinned is { } pinned)
        {
            _residentSorted.Add(pinned);
        }
        for (int i = 0; i < toEvict.Count; i++)
        {
            toEvict[i].State.Dispose();
            BudgetLease l = toEvict[i].Lease;
            _budget.Release(ref l);
        }

        // Enforce run directory bound AFTER releasing evicted resident entries so compaction has full frame-buffer headroom.
        if (_runs.Count >= 2
            && (_runs.Count >= _options.MaxDirectoryEntries || _budget.OrdinaryRemainingBytes < (2 * RunDirectoryEntryBytes)))
        {
            if (!TryCompactRuns(out failure))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Compact multiple immutable sorted state runs into a single replacement sorted run keeping only the highest
    /// <see cref="AggregateGroupState.StateVersion"/> per group key. Never invokes Step, Finalize, or host callbacks (T-SQL-59).
    /// </summary>
    public bool TryCompactRuns(out SqlFailure? failure)
    {
        failure = null;
        if (_runs.Count <= 1 || _tempStore is null)
        {
            return true;
        }

        int maxFanIn = ComputeAggregateMergeFanIn(needsOutputRun: true);
        int batchCount = Math.Min(_runs.Count, maxFanIn);
        List<TempRunManifest> batch = _runs.GetRange(0, batchCount);

        var readers = new StateRunReader[batchCount];
        int opened = 0;
        try
        {
            for (int i = 0; i < batchCount; i++)
            {
                if (!StateRunReader.TryOpen(
                        batch[i],
                        _tempStore,
                        _codecContext,
                        _descriptorVersion,
                        _keyDescriptorId,
                        _keyCount,
                        _aggCount,
                        _executionIncarnation,
                        _budget,
                        _cancellation,
                        out StateRunReader? reader,
                        out failure))
                {
                    for (int j = 0; j < opened; j++)
                    {
                        readers[j].Dispose();
                    }
                    return false;
                }
                readers[opened++] = reader!;
            }

            if (!_budget.TryReserve(BudgetAccount.ResidentDirectories, RunDirectoryEntryBytes, out BudgetLease newDirLease))
            {
                for (int j = 0; j < opened; j++)
                {
                    readers[j].Dispose();
                }
                failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "Resource.AggregateDirectoryBudget", "peak old+new directory budget exhausted during compaction");
                return false;
            }

            uint outRunId = _nextRunId++;
            TempFileOwner outOwner = _tempStore.RegisterFile($"agg-compact-{outRunId}");
            var outManifest = new TempRunManifest(outRunId, outOwner, TempRunKind.AggregateStateRun, _executionIncarnation, _keyDescriptorId, _descriptorVersion);
            if (!_tempStore.TryCreateFile(outOwner, out failure))
            {
                for (int j = 0; j < opened; j++)
                {
                    readers[j].Dispose();
                }
                outManifest.Abandon(_tempStore);
                _budget.Release(ref newDirLease);
                return false;
            }

            var outBuffer = new List<byte>(1024);
            ulong outCount = 0;

            if (!MergeStateReaders(
                    readers,
                    emit: state =>
                    {
                        bool ok = AggregateStateCodec.TryEncode(state, _keyDescriptorId, outBuffer, out SqlFailure? encFail, _codecContext, _cancellation);
                        if (ok)
                        {
                            outCount++;
                        }
                        return (ok, encFail);
                    },
                    out failure))
            {
                for (int j = 0; j < opened; j++)
                {
                    readers[j].Dispose();
                }
                outManifest.Abandon(_tempStore);
                _budget.Release(ref newDirLease);
                return false;
            }

            for (int j = 0; j < opened; j++)
            {
                readers[j].Dispose();
            }

            byte[] payloadBytes = [.. outBuffer];
            ulong payloadStart = TempRunHeader.HeaderBytes;
            if (!TempStoreIo.TryWriteExact(_tempStore, outOwner, payloadStart, payloadBytes, _cancellation, out failure))
            {
                outManifest.Abandon(_tempStore);
                _budget.Release(ref newDirLease);
                return false;
            }
            ulong payloadEnd = checked(payloadStart + (ulong)payloadBytes.Length);
            uint payloadCrc = TempCrc32.Compute(payloadBytes);
            var hdr = new TempRunHeader(
                TempRunHeader.ExpectedMagic,
                TempRunHeader.ExpectedFormatVersion,
                TempRecordCodec.CodecVersion,
                TempRunKind.AggregateStateRun,
                _keyDescriptorId,
                _executionIncarnation,
                outRunId,
                _descriptorVersion,
                outCount,
                payloadStart,
                payloadEnd,
                payloadCrc,
                0);
            byte[] hdrBytes = new byte[TempRunHeader.HeaderBytes];
            hdr.Write(hdrBytes);
            if (!TempStoreIo.TryWriteExact(_tempStore, outOwner, 0, hdrBytes, _cancellation, out failure))
            {
                outManifest.Abandon(_tempStore);
                _budget.Release(ref newDirLease);
                return false;
            }

            // Publish replacement compacted run BEFORE retiring superseded input runs.
            outManifest.Publish(outCount, payloadStart, payloadEnd, payloadCrc);

            for (int i = 0; i < batchCount; i++)
            {
                batch[i].Retire(_tempStore);
                BudgetLease oldLease = _runDirLeases[i];
                _budget.Release(ref oldLease);
            }
            _runs.RemoveRange(0, batchCount);
            _runDirLeases.RemoveRange(0, batchCount);
            _runs.Insert(0, outManifest);
            _runDirLeases.Insert(0, newDirLease);
            CompactionCount++;
            return true;
        }
        catch (Exception ex)
        {
            for (int j = 0; j < opened; j++)
            {
                readers[j]?.Dispose();
            }
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.CompactionFailed", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Drain all groups across the resident dirty map and all immutable sorted runs in ascending SQL key order,
    /// deduplicating by group key and selecting the greatest <see cref="AggregateGroupState.StateVersion"/>.
    /// <see cref="SpillableAggregateStore"/> disposes each yielded <see cref="AggregateGroupState"/> after
    /// <paramref name="onGroup"/> returns.
    /// </summary>
    public bool TryDrainInKeyOrder(Func<AggregateGroupState, SqlFailure?> onGroup, out SqlFailure? failure)
    {
        failure = null;
        if (_disposed)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.AggregateStoreDisposed", "aggregate store has been disposed");
            return false;
        }
        if (_cancellation.IsCancellationRequested)
        {
            failure = SettleOnCancel();
            return false;
        }
        if (_runs.Count == 0)
        {
            for (int i = 0; i < _residentSorted.Count; i++)
            {
                if (_cancellation.IsCancellationRequested)
                {
                    failure = SettleOnCancel();
                    return false;
                }
                AggregateGroupState s = _residentSorted[i].State;
                BudgetLease l = _residentSorted[i].Lease;
                _budget.Release(ref l);
                _residentSorted[i] = default;
                SqlFailure? cbFail = onGroup(s);
                s.Dispose();
                if (cbFail is not null)
                {
                    failure = cbFail;
                    for (int j = i + 1; j < _residentSorted.Count; j++)
                    {
                        _residentSorted[j].State.Dispose();
                        BudgetLease rem = _residentSorted[j].Lease;
                        _budget.Release(ref rem);
                    }
                    _residentSorted.Clear();
                    return false;
                }
            }
            _residentSorted.Clear();
            return true;
        }

        // Flush remaining resident groups or merge resident + runs cleanly.
        if (_residentSorted.Count > 0 && !EvictResidentBatch(out failure))
        {
            return false;
        }

        while (_runs.Count > ComputeAggregateMergeFanIn(needsOutputRun: false))
        {
            if (_cancellation.IsCancellationRequested)
            {
                failure = SettleOnCancel();
                return false;
            }
            if (!TryCompactRuns(out failure))
            {
                return false;
            }
        }

        var readers = new StateRunReader[_runs.Count];
        int opened = 0;
        try
        {
            for (int i = 0; i < _runs.Count; i++)
            {
                if (!StateRunReader.TryOpen(
                        _runs[i],
                        _tempStore!,
                        _codecContext,
                        _descriptorVersion,
                        _keyDescriptorId,
                        _keyCount,
                        _aggCount,
                        _executionIncarnation,
                        _budget,
                        _cancellation,
                        out StateRunReader? r,
                        out failure))
                {
                    for (int j = 0; j < opened; j++)
                    {
                        readers[j].Dispose();
                    }
                    return false;
                }
                readers[opened++] = r!;
            }

            if (!MergeStateReaders(
                    readers,
                    emit: state =>
                    {
                        SqlFailure? cbFail = onGroup(state);
                        return (cbFail is null, cbFail);
                    },
                    out failure))
            {
                return false;
            }
            return true;
        }
        finally
        {
            for (int j = 0; j < opened; j++)
            {
                readers[j]?.Dispose();
            }
            for (int i = 0; i < _runs.Count; i++)
            {
                _runs[i].Retire(_tempStore);
                BudgetLease dl = _runDirLeases[i];
                _budget.Release(ref dl);
            }
            _runs.Clear();
            _runDirLeases.Clear();
            _codecContext.ReleaseChunkFiles();
        }
    }

    private bool MergeStateReaders(
        StateRunReader[] readers,
        Func<AggregateGroupState, (bool Ok, SqlFailure? Failure)> emit,
        out SqlFailure? failure)
    {
        failure = null;
        while (true)
        {
            if (_cancellation.IsCancellationRequested)
            {
                failure = SettleOnCancel();
                return false;
            }

            // Find minimum key among active readers.
            int minIdx = -1;
            for (int i = 0; i < readers.Length; i++)
            {
                if (!readers[i].HasCurrent)
                {
                    continue;
                }
                if (minIdx < 0)
                {
                    minIdx = i;
                    continue;
                }
                if (!_comparer.TryCompare(readers[i].Current!.Keys, readers[minIdx].Current!.Keys, out int cmp, out failure))
                {
                    return false;
                }
                if (cmp < 0)
                {
                    minIdx = i;
                }
            }
            if (minIdx < 0)
            {
                return true;
            }

            // Collect all readers tied on this exact group key and keep only the highest StateVersion.
            AggregateGroupState best = readers[minIdx].TakeCurrent()!;
            if (!readers[minIdx].TryAdvance(out failure) && failure is not null)
            {
                best.Dispose();
                return false;
            }

            for (int i = 0; i < readers.Length; i++)
            {
                if (!readers[i].HasCurrent)
                {
                    continue;
                }
                if (!_comparer.TryAreSqlKeysEqual(best.Keys, readers[i].Current!.Keys, out bool tied, out failure))
                {
                    best.Dispose();
                    return false;
                }
                if (tied)
                {
                    AggregateGroupState candidate = readers[i].TakeCurrent()!;
                    if (!readers[i].TryAdvance(out failure) && failure is not null)
                    {
                        best.Dispose();
                        candidate.Dispose();
                        return false;
                    }
                    if (candidate.StateVersion > best.StateVersion)
                    {
                        best.Dispose();
                        best = candidate;
                    }
                    else
                    {
                        candidate.Dispose();
                    }
                }
            }

            (bool ok, SqlFailure? emitFail) = emit(best);
            if (!ok)
            {
                best.Dispose();
                failure = emitFail;
                return false;
            }
            best.Dispose();
        }
    }

    private bool TryFindResidentIndex(ReadOnlySpan<NativeVariant> groupKeys, out int foundIndex, out int insertPos, out SqlFailure? failure)
    {
        foundIndex = -1;
        failure = null;
        int lo = 0, hi = _residentSorted.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (!_comparer.TryCompare(groupKeys, _residentSorted[mid].State.Keys, out int cmp, out failure))
            {
                insertPos = lo;
                return false;
            }
            if (cmp == 0)
            {
                foundIndex = mid;
                insertPos = mid;
                return true;
            }
            if (cmp < 0)
            {
                hi = mid;
            }
            else
            {
                lo = mid + 1;
            }
        }
        insertPos = lo;
        return false;
    }

    private bool TryLoadLatestFromRuns(
        ReadOnlySpan<NativeVariant> groupKeys,
        out AggregateGroupState? latest,
        out SqlFailure? failure)
    {
        latest = null;
        failure = null;
        for (int r = _runs.Count - 1; r >= 0; r--)
        {
            if (!StateRunReader.TryOpen(
                    _runs[r],
                    _tempStore!,
                    _codecContext,
                    _descriptorVersion,
                    _keyDescriptorId,
                    _keyCount,
                    _aggCount,
                    _executionIncarnation,
                    _budget,
                    _cancellation,
                    out StateRunReader? reader,
                    out failure))
            {
                latest?.Dispose();
                latest = null;
                return false;
            }
            using StateRunReader activeReader = reader!;
            while (activeReader.HasCurrent)
            {
                if (!_comparer.TryCompare(groupKeys, activeReader.Current!.Keys, out int cmp, out failure))
                {
                    latest?.Dispose();
                    latest = null;
                    return false;
                }
                if (cmp == 0)
                {
                    AggregateGroupState match = activeReader.TakeCurrent()!;
                    if (latest is null || match.StateVersion > latest.StateVersion)
                    {
                        latest?.Dispose();
                        latest = match;
                    }
                    else
                    {
                        match.Dispose();
                    }
                    break;
                }
                if (cmp < 0)
                {
                    break; // sorted run passed target key
                }
                if (!activeReader.TryAdvance(out failure) && failure is not null)
                {
                    latest?.Dispose();
                    latest = null;
                    return false;
                }
            }
        }
        return true;
    }

    private long EstimateGroupBytes(AggregateGroupState state)
    {
        long bytes = checked(ResidentGroupOverheadBytes + TempRecordCodec.EstimateOwnedBytes(state.Keys) + (state.Accumulators.Length * 64L));
        for (int a = 0; a < state.Accumulators.Length; a++)
        {
            NativeVariant accVal = state.Accumulators[a].Value;
            bytes = checked(bytes + TempRecordCodec.EstimateOwnedBytes(new ReadOnlySpan<NativeVariant>(in accVal)));
        }
        return bytes;
    }

    private SqlFailure SettleOnCancel()
    {
        SettleAllResources();
        if (_tempStore is not null)
        {
            TempSettlementReport report = _tempStore.CancelAndSettle();
            SqlFailure? sec = report.SecondaryFailures.Count > 0 ? report.SecondaryFailures[0] : null;
            return SqlFailure.Canceled(SqlPhase.Open, "query execution was canceled", sec);
        }
        return SqlFailure.Canceled(SqlPhase.Open);
    }

    private void SettleAllResources()
    {
        for (int i = 0; i < _residentSorted.Count; i++)
        {
            _residentSorted[i].State?.Dispose();
            BudgetLease l = _residentSorted[i].Lease;
            _budget.Release(ref l);
        }
        _residentSorted.Clear();

        foreach (TempRunManifest run in _runs)
        {
            run.Abandon(_tempStore);
        }
        _runs.Clear();

        for (int i = 0; i < _runDirLeases.Count; i++)
        {
            BudgetLease l = _runDirLeases[i];
            _budget.Release(ref l);
        }
        _runDirLeases.Clear();

        _codecContext.ReleaseChunkFiles();
        _budget.Release(ref _cleanupLease);
        _operatorScope.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        SettleAllResources();
        GC.SuppressFinalize(this);
    }

    private int ComputeAggregateMergeFanIn(bool needsOutputRun)
    {
        long perReader = StateRunReader.BaseFrameBufferBytes;
        long transientExtra = Math.Max(0L, _maxObservedFrameBytes - perReader);
        long fixedOverhead = (needsOutputRun ? RunDirectoryEntryBytes : 0L) + transientExtra;
        long available = _budget.OrdinaryRemainingBytes;
        if (available <= fixedOverhead + (2L * perReader))
        {
            return 2;
        }
        long maxByBudget = (available - fixedOverhead) / perReader;
        return (int)Math.Clamp(maxByBudget, 2, Math.Max(2, _options.MaxMergeFanIn));
    }

    private sealed class StateRunReader : IDisposable
    {
        internal const int BaseFrameBufferBytes = AggregateStateCodec.EnvelopeHeaderBytes;

        private readonly TempRunManifest _manifest;
        private readonly ISqlTempStore _store;
        private readonly TempCodecContext _codecContext;
        private readonly SqlExecutionBudget _budget;
        private readonly uint _descriptorVersion;
        private readonly uint _keyDescriptorId;
        private readonly int _keyCount;
        private readonly int _aggCount;
        private readonly CancellationToken _cancellation;
        private readonly ulong _payloadEnd;
        private readonly uint _expectedPayloadCrc;
        private ulong _fileOffset;
        private ulong _recordsRead;
        private uint _runningCrc;
        private byte[] _frameBuffer;
        private BudgetLease _frameLease;
        private AggregateGroupState? _current;
        private bool _disposed;

        private StateRunReader(
            TempRunManifest manifest,
            ISqlTempStore store,
            TempCodecContext codecContext,
            SqlExecutionBudget budget,
            BudgetLease frameLease,
            uint descriptorVersion,
            uint keyDescriptorId,
            int keyCount,
            int aggCount,
            ulong payloadStart,
            ulong payloadEnd,
            uint expectedPayloadCrc,
            CancellationToken cancellation)
        {
            _manifest = manifest;
            _store = store;
            _codecContext = codecContext;
            _budget = budget;
            _frameLease = frameLease;
            _descriptorVersion = descriptorVersion;
            _keyDescriptorId = keyDescriptorId;
            _keyCount = keyCount;
            _aggCount = aggCount;
            _cancellation = cancellation;
            _fileOffset = payloadStart;
            _payloadEnd = payloadEnd;
            _expectedPayloadCrc = expectedPayloadCrc;
            _frameBuffer = new byte[BaseFrameBufferBytes];
        }

        public bool HasCurrent => _current is not null;

        public AggregateGroupState? Current => _current;

        public static bool TryOpen(
            TempRunManifest manifest,
            ISqlTempStore store,
            TempCodecContext codecContext,
            uint descriptorVersion,
            uint keyDescriptorId,
            int keyCount,
            int aggCount,
            ulong executionIncarnation,
            SqlExecutionBudget budget,
            CancellationToken cancellation,
            out StateRunReader? reader,
            out SqlFailure? failure)
        {
            reader = null;
            failure = null;
            if (manifest.State != TempRunState.Published)
            {
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.UnpublishedAggregateRun", $"aggregate run {manifest.RunId} not published");
                return false;
            }
            byte[] hdrBuf = new byte[TempRunHeader.HeaderBytes];
            if (!TempStoreIo.TryReadExact(store, manifest.FileOwner, 0, hdrBuf, cancellation, out failure))
            {
                return false;
            }
            if (!TempRunHeader.TryReadValidated(
                    hdrBuf,
                    manifest.FileOwner.ReadableExtent,
                    executionIncarnation,
                    keyDescriptorId,
                    descriptorVersion,
                    TempRunKind.AggregateStateRun,
                    out TempRunHeader header,
                    out failure))
            {
                return false;
            }
            int initialBytes = BaseFrameBufferBytes;
            if (!budget.TryReserve(BudgetAccount.TempRecords, initialBytes, out BudgetLease frameLease))
            {
                failure = SqlFailure.ResourceExceeded(
                    SqlPhase.Open,
                    "Resource.AggregateMergeBufferBudget",
                    $"insufficient budget for aggregate state run reader buffer ({initialBytes} bytes)");
                return false;
            }
            var r = new StateRunReader(
                manifest,
                store,
                codecContext,
                budget,
                frameLease,
                descriptorVersion,
                keyDescriptorId,
                keyCount,
                aggCount,
                header.PayloadStartOffset,
                header.ValidPayloadEndOffset,
                header.PayloadCrc32,
                cancellation);
            if (!r.TryAdvance(out failure) && failure is not null)
            {
                r.Dispose();
                return false;
            }
            reader = r;
            return true;
        }

        public AggregateGroupState? TakeCurrent()
        {
            AggregateGroupState? c = _current;
            _current = null;
            return c;
        }

        public bool TryAdvance(out SqlFailure? failure)
        {
            failure = null;
            if (_current is not null)
            {
                _current.Dispose();
                _current = null;
            }
            if (_cancellation.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                return false;
            }
            if (_fileOffset >= _payloadEnd)
            {
                if (_recordsRead != _manifest.RecordCount)
                {
                    failure = SqlFailure.TempWork(
                        SqlPhase.Open,
                        "TempWork.AggregateRunRecordCountMismatch",
                        $"aggregate run {_manifest.RunId} ended after {_recordsRead}, expected {_manifest.RecordCount}");
                    return false;
                }
                if (_runningCrc != _expectedPayloadCrc)
                {
                    failure = SqlFailure.TempWork(
                        SqlPhase.Open,
                        "TempWork.CorruptAggregateRun",
                        $"aggregate run {_manifest.RunId} CRC mismatch");
                    return false;
                }
                return false;
            }

            ulong remaining = _payloadEnd - _fileOffset;
            if (remaining < AggregateStateCodec.EnvelopeHeaderBytes)
            {
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.TruncatedAggregateEnvelope", "aggregate run ends mid-envelope");
                return false;
            }
            if (!TempStoreIo.TryReadExact(
                    _store,
                    _manifest.FileOwner,
                    _fileOffset,
                    _frameBuffer.AsMemory(0, AggregateStateCodec.EnvelopeHeaderBytes),
                    _cancellation,
                    out failure))
            {
                return false;
            }

            uint totalBytes = BinaryPrimitives.ReadUInt32LittleEndian(_frameBuffer.AsSpan(0, 4));
            if (totalBytes < AggregateStateCodec.EnvelopeHeaderBytes
                || totalBytes > (uint)_codecContext.MaxRecordFrameBytes
                || totalBytes > remaining)
            {
                failure = SqlFailure.TempWork(
                    SqlPhase.Open,
                    "TempWork.InvalidAggregateEnvelopeLength",
                    $"aggregate envelope length {totalBytes} invalid for remaining {remaining}");
                return false;
            }

            byte[] readBuf = _frameBuffer;
            bool grewLease = false;
            if ((int)totalBytes > _frameBuffer.Length)
            {
                if (!_budget.TryResize(ref _frameLease, (long)totalBytes))
                {
                    failure = SqlFailure.ResourceExceeded(
                        SqlPhase.Open,
                        "Resource.AggregateMergeFrameBudget",
                        $"aggregate state frame buffer ({totalBytes} bytes) exceeds ordinary execution budget");
                    return false;
                }
                grewLease = true;
            }

            try
            {
                if (grewLease)
                {
                    readBuf = new byte[(int)totalBytes];
                    _frameBuffer.AsSpan(0, AggregateStateCodec.EnvelopeHeaderBytes).CopyTo(readBuf);
                }
                int rest = (int)totalBytes - AggregateStateCodec.EnvelopeHeaderBytes;
                if (rest > 0 && !TempStoreIo.TryReadExact(
                        _store,
                        _manifest.FileOwner,
                        checked(_fileOffset + AggregateStateCodec.EnvelopeHeaderBytes),
                        readBuf.AsMemory(AggregateStateCodec.EnvelopeHeaderBytes, rest),
                        _cancellation,
                        out failure))
                {
                    return false;
                }

                ReadOnlySpan<byte> frame = readBuf.AsSpan(0, (int)totalBytes);
                _runningCrc = TempCrc32.Update(_runningCrc, frame);

                if (!AggregateStateCodec.TryDecode(
                        frame,
                        _descriptorVersion,
                        _keyDescriptorId,
                        _keyCount,
                        _aggCount,
                        out AggregateGroupState? decoded,
                        out int consumed,
                        out failure,
                        _codecContext))
                {
                    return false;
                }
                if (consumed != (int)totalBytes)
                {
                    decoded?.Dispose();
                    failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.AggregateFrameMismatch", "aggregate envelope consumed mismatch");
                    return false;
                }

                _fileOffset = checked(_fileOffset + totalBytes);
                _recordsRead++;
                _current = decoded;
                return true;
            }
            finally
            {
                if (grewLease)
                {
                    _ = _budget.TryResize(ref _frameLease, _frameBuffer.Length);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _current?.Dispose();
            _current = null;
            _budget.Release(ref _frameLease);
        }
    }
}
