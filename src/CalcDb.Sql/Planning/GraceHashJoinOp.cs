using System.Buffers;
using System.Buffers.Binary;

using CalcDb.Expressions;
using CalcDb.Foundation;
using CalcDb.Sql.Specialization;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Planning;

/// <summary>One emitted row pair from <see cref="GraceHashJoinOp"/> (left/probe payload + right/build payload).</summary>
public readonly struct GraceJoinMatch(
    bool hasLeft,
    NativeVariant[] leftPayload,
    long leftOrderToken,
    uint leftProvenanceHandle,
    bool hasRight,
    NativeVariant[] rightPayload,
    long rightOrderToken,
    uint rightProvenanceHandle)
{
    public bool HasLeft { get; } = hasLeft;
    public NativeVariant[] LeftPayload { get; } = leftPayload;
    public long LeftOrderToken { get; } = leftOrderToken;
    public uint LeftProvenanceHandle { get; } = leftProvenanceHandle;
    public bool HasRight { get; } = hasRight;
    public NativeVariant[] RightPayload { get; } = rightPayload;
    public long RightOrderToken { get; } = rightOrderToken;
    public uint RightProvenanceHandle { get; } = rightProvenanceHandle;
}

/// <summary>
/// General compound-key, multi-type, spillable Grace-Hash Join operator supporting <c>INNER</c>, <c>LEFT</c>,
/// <c>RIGHT</c>, <c>SEMI</c>, and <c>ANTI</c> (including 3VL <c>NullAwareAnti</c> for <c>NOT IN</c>, T-SQL-28)
/// over <see cref="ISqlTempStore"/> and <see cref="SqlExecutionBudget"/> (Book v1.3 II-11 §§19, 33, T-SQL-38..41,
/// W-14 Phase 3).
/// <para>
/// Starts resident in memory; when build state exceeds budget, transitions cleanly to P-way partitioned Grace-Hash
/// spill via <see cref="TempRecordCodec"/> + <see cref="TempStoreIo"/> (recording
/// <see cref="PlanContinuationEventKind.RunSpilled"/> and <see cref="PlanContinuationEventKind.HashStateTransferred"/>),
/// with salted recursive re-partitioning (<see cref="MaxRecursionDepth"/>) and bounded-memory
/// <see cref="ExternalMergeSort"/> sort-merge join fallback for extreme key skew or unhashable domains.
/// All hash matches are verified by <see cref="SqlKeyComparer.TryAreSqlKeysEqual"/> respecting database collation.
/// </para>
/// </summary>
public sealed unsafe class GraceHashJoinOp : IDisposable
{
    private const int DefaultPartitionCount = 16;
    private const int MaxRecursionDepth = 2;
    private const long PerEntryOverheadBytes = 96;
    private const long BucketSlotBytes = 4;
    private const uint JoinRecordKeyDescriptorId = 0x4748_4A31u; // "GHJ1"

    private readonly LogicalJoinKind _joinKind;
    private readonly bool _nullAwareAnti;
    private readonly SqlKeyComparer _comparer;
    private readonly TextCollation? _collation;
    private readonly IReadOnlyList<SqlKeyColumnSpec>? _keySpecs;
    private readonly int _keyCount;
    private readonly int _buildPayloadCount;
    private readonly int _probePayloadCount;
    private readonly SqlExecutionBudget _budget;
    private readonly ISqlTempStore? _tempStore;
    private readonly SqlExecutionOptions _options;
    private readonly ulong _hashSeed;
    private readonly PlanExecutionTracker? _tracker;
    private readonly int _operatorId;
    private readonly int _partitionCount;
    private readonly CancellationToken _cancellation;

    private struct BuildEntry
    {
        public ulong Hash;
        public int NextInBucket;
        public NativeVariant[] Keys;
        public NativeVariant[] Payload;
        public long OrderToken;
        public uint ProvenanceHandle;
        public bool Matched;
        public BudgetLease Lease;
    }

    private sealed class PartitionStream : IDisposable
    {
        internal const int IoBufferSize = 64 * 1024; // 65536 bytes (Perf-5 / H-2)

        public readonly TempFileOwner Owner;
        public ulong ByteLength;
        public ulong BytesRead;
        public long RecordCount;
        private ulong _flushedLength;
        private byte[]? _writeBuf;
        private int _writePos;
        private bool _disposed;

        public PartitionStream(TempFileOwner owner) => Owner = owner;

        public bool TryAppend(
            ISqlTempStore store,
            ReadOnlySpan<NativeVariant> keys,
            ReadOnlySpan<NativeVariant> payload,
            long orderToken,
            uint provenanceHandle,
            out SqlFailure? failure,
            CancellationToken cancellation = default)
        {
            failure = null;
            if (cancellation.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                return false;
            }

            _writeBuf ??= ArrayPool<byte>.Shared.Rent(IoBufferSize);
            int remaining = IoBufferSize - _writePos;
            if (TempRecordCodec.TryEncode(
                keys,
                payload,
                orderToken,
                provenanceHandle,
                JoinRecordKeyDescriptorId,
                flags: 0,
                _writeBuf.AsSpan(_writePos, remaining),
                out int written,
                out bool bufferTooSmall,
                out failure,
                cancellation: cancellation))
            {
                _writePos += written;
                ByteLength += (ulong)written;
                RecordCount++;
                return true;
            }

            if (!bufferTooSmall)
            {
                return false;
            }

            // Record did not fit in remaining buffer tail: flush currently buffered bytes as one chunk first.
            if (_writePos > 0 && !TryFlushBufferedWrites(store, cancellation, out failure))
            {
                return false;
            }

            if (written <= IoBufferSize)
            {
                if (!TempRecordCodec.TryEncode(
                    keys,
                    payload,
                    orderToken,
                    provenanceHandle,
                    JoinRecordKeyDescriptorId,
                    flags: 0,
                    _writeBuf.AsSpan(0, IoBufferSize),
                    out written,
                    out _,
                    out failure,
                    cancellation: cancellation))
                {
                    return false;
                }
                _writePos = written;
                ByteLength += (ulong)written;
                RecordCount++;
                return true;
            }

            // Oversized record (> 64 KiB): encode directly into a pooled oversized buffer and write through.
            byte[] oversized = ArrayPool<byte>.Shared.Rent(written);
            try
            {
                if (!TempRecordCodec.TryEncode(
                    keys,
                    payload,
                    orderToken,
                    provenanceHandle,
                    JoinRecordKeyDescriptorId,
                    flags: 0,
                    oversized.AsSpan(0, written),
                    out int encodedLen,
                    out _,
                    out failure,
                    cancellation: cancellation))
                {
                    return false;
                }
                if (!TempStoreIo.TryWriteExact(store, Owner, _flushedLength, oversized.AsMemory(0, encodedLen), cancellation, out failure))
                {
                    return false;
                }
                _flushedLength += (ulong)encodedLen;
                ByteLength += (ulong)encodedLen;
                RecordCount++;
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(oversized, clearArray: false);
            }
        }

        /// <summary>Flushes any trailing buffered write bytes and returns the pooled 64 KiB write buffer.</summary>
        public bool TrySealForRead(ISqlTempStore store, CancellationToken cancellation, out SqlFailure? failure)
        {
            failure = null;
            if (_writePos > 0 && !TryFlushBufferedWrites(store, cancellation, out failure))
            {
                return false;
            }
            ReturnWriteBuffer();
            return true;
        }

        private bool TryFlushBufferedWrites(ISqlTempStore store, CancellationToken cancellation, out SqlFailure? failure)
        {
            failure = null;
            if (_writePos == 0 || _writeBuf is null)
            {
                return true;
            }
            if (!TempStoreIo.TryWriteExact(store, Owner, _flushedLength, _writeBuf.AsMemory(0, _writePos), cancellation, out failure))
            {
                return false;
            }
            _flushedLength += (ulong)_writePos;
            _writePos = 0;
            return true;
        }

        public bool TryReadAll(
            ISqlTempStore store,
            int keyCount,
            int payloadCount,
            Func<NativeVariant[], NativeVariant[], long, uint, SqlFailure?> onRecord,
            out SqlFailure? failure,
            CancellationToken cancellation = default) =>
            TryReadAll(store, keyCount, payloadCount, onRecord, out failure, shouldStop: null, cancellation: cancellation);

        public bool TryReadAll(
            ISqlTempStore store,
            int keyCount,
            int payloadCount,
            Func<NativeVariant[], NativeVariant[], long, uint, SqlFailure?> onRecord,
            out SqlFailure? failure,
            Func<bool>? shouldStop,
            CancellationToken cancellation = default)
        {
            failure = null;
            if (RecordCount == 0 || ByteLength == 0)
            {
                return true;
            }
            if (!TrySealForRead(store, cancellation, out failure))
            {
                return false;
            }

            byte[] readBuf = ArrayPool<byte>.Shared.Rent(IoBufferSize);
            NativeVariant[] keys = keyCount == 0 ? [] : new NativeVariant[keyCount];
            NativeVariant[] payload = payloadCount == 0 ? [] : new NativeVariant[payloadCount];

            try
            {
                ulong filePos = 0;
                int bufPos = 0;
                int bufEnd = 0;
                ulong recordOffset = 0;

                while (recordOffset < ByteLength)
                {
                    if (shouldStop is not null && shouldStop())
                    {
                        return true;
                    }
                    if (cancellation.IsCancellationRequested)
                    {
                        failure = SqlFailure.Canceled(SqlPhase.Open);
                        return false;
                    }

                    int available = bufEnd - bufPos;
                    if (available < TempRecordCodec.HeaderBytes)
                    {
                        if (available > 0 && bufPos > 0)
                        {
                            Buffer.BlockCopy(readBuf, bufPos, readBuf, 0, available);
                        }
                        bufPos = 0;
                        bufEnd = available;

                        int toRead = (int)Math.Min((ulong)(IoBufferSize - bufEnd), ByteLength - filePos);
                        if (bufEnd + toRead < TempRecordCodec.HeaderBytes)
                        {
                            failure = SqlFailure.TempWork(
                                SqlPhase.Open,
                                "TempWork.CorruptJoinPartition",
                                $"Truncated join partition header at offset {recordOffset} (remaining {ByteLength - recordOffset} < {TempRecordCodec.HeaderBytes}).");
                            return false;
                        }
                        if (!TempStoreIo.TryReadExact(store, Owner, filePos, readBuf.AsMemory(bufEnd, toRead), cancellation, out failure))
                        {
                            return false;
                        }
                        filePos += (ulong)toRead;
                        bufEnd += toRead;
                        available = bufEnd;
                    }

                    uint totalLen = BinaryPrimitives.ReadUInt32LittleEndian(readBuf.AsSpan(bufPos, TempRecordCodec.HeaderBytes));
                    if (totalLen < TempRecordCodec.HeaderBytes || totalLen > ByteLength - recordOffset)
                    {
                        failure = SqlFailure.TempWork(
                            SqlPhase.Open,
                            "TempWork.CorruptJoinPartition",
                            $"Invalid join partition frame length {totalLen} at offset {recordOffset}.");
                        return false;
                    }

                    TempRecordHeader hdr;
                    if (totalLen <= (uint)IoBufferSize)
                    {
                        if (available < (int)totalLen)
                        {
                            if (available > 0 && bufPos > 0)
                            {
                                Buffer.BlockCopy(readBuf, bufPos, readBuf, 0, available);
                            }
                            bufPos = 0;
                            bufEnd = available;

                            int toRead = (int)Math.Min((ulong)(IoBufferSize - bufEnd), ByteLength - filePos);
                            if (bufEnd + toRead < (int)totalLen)
                            {
                                failure = SqlFailure.TempWork(
                                    SqlPhase.Open,
                                    "TempWork.CorruptJoinPartition",
                                    $"Truncated join partition frame of length {totalLen} at offset {recordOffset}.");
                                return false;
                            }
                            if (!TempStoreIo.TryReadExact(store, Owner, filePos, readBuf.AsMemory(bufEnd, toRead), cancellation, out failure))
                            {
                                return false;
                            }
                            filePos += (ulong)toRead;
                            bufEnd += toRead;
                        }

                        ReadOnlySpan<byte> frameSpan = readBuf.AsSpan(bufPos, (int)totalLen);
                        bufPos += (int)totalLen;
                        BytesRead += totalLen;

                        if (!TempRecordCodec.TryDecode(
                            frameSpan,
                            keys,
                            payload,
                            out hdr,
                            out _,
                            out failure,
                            expectedKeyDescriptorId: JoinRecordKeyDescriptorId))
                        {
                            return false;
                        }
                    }
                    else
                    {
                        if (totalLen > (uint)TempCodecContext.DefaultMaxRecordFrameBytes)
                        {
                            failure = SqlFailure.TempWork(
                                SqlPhase.Open,
                                "TempWork.InvalidRecordLength",
                                $"record length {totalLen} outside [32, {TempCodecContext.DefaultMaxRecordFrameBytes}]");
                            return false;
                        }
                        int frameLen = (int)totalLen;
                        byte[] oversized = ArrayPool<byte>.Shared.Rent(frameLen);
                        try
                        {
                            // Since totalLen > IoBufferSize >= available, all buffered bytes belong to this oversized record.
                            int copied = available;
                            if (copied > 0)
                            {
                                Buffer.BlockCopy(readBuf, bufPos, oversized, 0, copied);
                            }
                            bufPos = 0;
                            bufEnd = 0;

                            int remaining = frameLen - copied;
                            if (!TempStoreIo.TryReadExact(store, Owner, filePos, oversized.AsMemory(copied, remaining), cancellation, out failure))
                            {
                                return false;
                            }
                            filePos += (ulong)remaining;
                            BytesRead += totalLen;

                            if (!TempRecordCodec.TryDecode(
                                oversized.AsSpan(0, frameLen),
                                keys,
                                payload,
                                out hdr,
                                out _,
                                out failure,
                                expectedKeyDescriptorId: JoinRecordKeyDescriptorId))
                            {
                                return false;
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(oversized, clearArray: false);
                        }
                    }

                    try
                    {
                        failure = onRecord(keys, payload, hdr.OrderToken, hdr.ProvenanceHandle);
                        if (failure is not null)
                        {
                            return false;
                        }
                    }
                    finally
                    {
                        ClearCells(keys);
                        ClearCells(payload);
                    }

                    recordOffset += totalLen;
                }
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(readBuf, clearArray: false);
            }
        }

        private void ReturnWriteBuffer()
        {
            byte[]? buf = _writeBuf;
            if (buf is not null)
            {
                _writeBuf = null;
                _writePos = 0;
                ArrayPool<byte>.Shared.Return(buf, clearArray: false);
            }
        }

        public void Dispose(ISqlTempStore store)
        {
            if (_disposed) return;
            _disposed = true;
            ReturnWriteBuffer();
            store.TryCloseAndDelete(Owner, out _);
        }

        public void Dispose()
        {
            ReturnWriteBuffer();
        }
    }

    // Resident hash table state (FIFO bucket chains preserve exact inner build order!)
    private int[] _buckets = [];
    private int[] _bucketTails = [];
    private readonly List<BuildEntry> _entries = [];
    private BudgetLease _bucketsLease;
    // Gate 4 M-2: budgeted + spillable NULL-key build rows (preserved ONLY for RIGHT join!)
    private readonly List<BuildEntry> _nullBuildRows = [];
    private PartitionStream? _nullBuildPartition;

    // Spilled Grace-Hash partition state
    private bool _spilledToPartitions;
    private PartitionStream[]? _buildPartitions;
    private PartitionStream[]? _probePartitions;

    // Sort-Merge fallback state (unhashable domain or extreme skew)
    private bool _usingSortMerge;
    private bool _trackPreMatchedRight;
    private ExternalMergeSort? _buildMergeSorter;
    private ExternalMergeSort? _probeMergeSorter;

    private bool _sawBuildNull;
    private bool _buildFinished;
    private bool _probeFinished;
    private long _buildRowCount;
    private long _probeRowCount;
    private bool _disposed;

    public GraceHashJoinOp(
        LogicalJoinKind joinKind,
        SqlKeyComparer comparer,
        int keyCount,
        int buildPayloadCount,
        int probePayloadCount,
        SqlExecutionBudget budget,
        ISqlTempStore? tempStore = null,
        SqlExecutionOptions? options = null,
        bool nullAwareAnti = false,
        PlanExecutionTracker? tracker = null,
        int operatorId = 1,
        int partitionCount = DefaultPartitionCount,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(comparer);
        ArgumentNullException.ThrowIfNull(budget);
        if (keyCount <= 0 || buildPayloadCount < 0 || probePayloadCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(keyCount));
        }

        _joinKind = joinKind;
        _nullAwareAnti = nullAwareAnti;
        _comparer = comparer;
        _collation = comparer.Collation;
        _keySpecs = comparer.Columns;
        _keyCount = keyCount;
        _buildPayloadCount = buildPayloadCount;
        _probePayloadCount = probePayloadCount;
        _budget = budget;
        _tempStore = tempStore;
        _options = options ?? new SqlExecutionOptions { Budget = budget, TempStore = tempStore };
        _hashSeed = _options.HashSeed;
        _tracker = tracker ?? _options.PlanTracker;
        _operatorId = operatorId;
        _partitionCount = Math.Clamp(partitionCount, 2, 64);
        _cancellation = cancellation;

        int initialBuckets = 16;
        if (_budget.TryReserve(BudgetAccount.OperatorState, initialBuckets * BucketSlotBytes * 2L, out _bucketsLease))
        {
            _buckets = new int[initialBuckets];
            _bucketTails = new int[initialBuckets];
            Array.Fill(_buckets, -1);
            Array.Fill(_bucketTails, -1);
        }
    }

    private long _retiredSpillWriteBytes;
    private long _retiredSpillReadBytes;
    private int _retiredSpillPartitionCount;

    public bool DidSpill => _spilledToPartitions || _usingSortMerge || _nullBuildPartition is not null;
    public bool UsedSortMergeFallback => _usingSortMerge;
    public bool SawBuildNull => _sawBuildNull;
    public long BuildRowCount => _buildRowCount;
    public long ProbeRowCount => _probeRowCount;
    public int PartitionCount => _partitionCount;

    /// <summary>Total bytes written to temporary spill files/partitions by this join execution (Gate 4 M-4).</summary>
    public long SpillTempWriteBytes
    {
        get
        {
            long total = _retiredSpillWriteBytes;
            if (_buildPartitions is not null)
            {
                for (int i = 0; i < _buildPartitions.Length; i++)
                {
                    if (_buildPartitions[i] is { } p) total += (long)p.ByteLength;
                }
            }
            if (_probePartitions is not null)
            {
                for (int i = 0; i < _probePartitions.Length; i++)
                {
                    if (_probePartitions[i] is { } p) total += (long)p.ByteLength;
                }
            }
            if (_nullBuildPartition is not null) total += (long)_nullBuildPartition.ByteLength;
            return total;
        }
    }

    /// <summary>Total bytes read back from temporary spill files/partitions by this join execution (Gate 4 M-4).</summary>
    public long SpillTempReadBytes
    {
        get
        {
            long total = _retiredSpillReadBytes;
            if (_buildPartitions is not null)
            {
                for (int i = 0; i < _buildPartitions.Length; i++)
                {
                    if (_buildPartitions[i] is { } p) total += (long)p.BytesRead;
                }
            }
            if (_probePartitions is not null)
            {
                for (int i = 0; i < _probePartitions.Length; i++)
                {
                    if (_probePartitions[i] is { } p) total += (long)p.BytesRead;
                }
            }
            if (_nullBuildPartition is not null) total += (long)_nullBuildPartition.BytesRead;
            return total;
        }
    }

    /// <summary>Number of non-empty temporary spill partitions or sort-merge runs created by this join execution (Gate 4 M-4).</summary>
    public int SpillPartitionCount
    {
        get
        {
            int count = _retiredSpillPartitionCount;
            if (_buildPartitions is not null)
            {
                for (int i = 0; i < _buildPartitions.Length; i++)
                {
                    if (_buildPartitions[i] is { RecordCount: > 0 }) count++;
                }
            }
            if (_probePartitions is not null)
            {
                for (int i = 0; i < _probePartitions.Length; i++)
                {
                    if (_probePartitions[i] is { RecordCount: > 0 }) count++;
                }
            }
            if (_nullBuildPartition is { RecordCount: > 0 }) count++;
            if (_buildMergeSorter is not null) count += _buildMergeSorter.SpilledRunCount;
            if (_probeMergeSorter is not null) count += _probeMergeSorter.SpilledRunCount;
            return count;
        }
    }

    /// <summary>Admits one row from the build (right) side into the Grace-Hash join.</summary>
    public bool TryAddBuildRow(
        ReadOnlySpan<NativeVariant> keys,
        ReadOnlySpan<NativeVariant> payload,
        long orderToken,
        uint provenanceHandle,
        out SqlFailure? failure)
    {
        failure = null;
        if (_buildFinished)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "InvalidState", "GraceHashJoinOp build phase already finished.");
            return false;
        }
        if (_cancellation.IsCancellationRequested)
        {
            failure = SqlFailure.Canceled(SqlPhase.Open);
            return false;
        }

        _buildRowCount++;

        if (HasAnyNull(keys))
        {
            _sawBuildNull = true;
            if (_joinKind == LogicalJoinKind.Right)
            {
                // RIGHT join MUST preserve unmatched build rows even when their join key is NULL (Gate 4 M-2: budgeted & spillable!).
                if (!TryAddNullBuildRow(payload, orderToken, provenanceHandle, out failure))
                {
                    return false;
                }
            }
            return true;
        }

        if (_usingSortMerge)
        {
            return TryAddBuildToMergeSorter(keys, payload, orderToken, provenanceHandle, preMatched: false, out failure);
        }

        if (!RelationalHash.TryHashTuple(keys, _collation, _hashSeed, out ulong hash, _keySpecs))
        {
            return TransitionToSortMergeAndAddBuild(keys, payload, orderToken, provenanceHandle, out failure);
        }

        if (_spilledToPartitions)
        {
            int part = (int)(hash % (ulong)_partitionCount);
            return _buildPartitions![part].TryAppend(_tempStore!, keys, payload, orderToken, provenanceHandle, out failure, _cancellation);
        }

        if (!TryInsertResidentBuild(hash, keys, payload, orderToken, provenanceHandle))
        {
            return TransitionToPartitionsAndAddBuild(hash, keys, payload, orderToken, provenanceHandle, out failure);
        }
        return true;
    }

    private bool TryAddNullBuildRow(
        ReadOnlySpan<NativeVariant> payload,
        long orderToken,
        uint provenanceHandle,
        out SqlFailure? failure)
    {
        failure = null;
        if (_nullBuildPartition is not null)
        {
            return _nullBuildPartition.TryAppend(_tempStore!, [], payload, orderToken, provenanceHandle, out failure, _cancellation);
        }

        long estBytes = PerEntryOverheadBytes + TempRecordCodec.EstimateOwnedBytes(payload);
        if (_budget.TryReserve(BudgetAccount.RowValueOwners, estBytes, out BudgetLease lease))
        {
            _nullBuildRows.Add(new BuildEntry
            {
                Keys = [],
                Payload = CopyArray(payload),
                OrderToken = orderToken,
                ProvenanceHandle = provenanceHandle,
                Matched = false,
                Lease = lease,
            });
            return true;
        }

        if (_tempStore is null)
        {
            failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", $"GraceHashJoinOp RIGHT-join NULL build rows exceeded budget ({_budget.OrdinaryLimitBytes} bytes) without ISqlTempStore.");
            return false;
        }

        TempFileOwner owner = _tempStore.RegisterFile("ghj-null-build");
        if (!_tempStore.TryCreateFile(owner, out failure))
        {
            _tempStore.TryCloseAndDelete(owner, out _);
            return false;
        }
        _nullBuildPartition = new PartitionStream(owner);
        try
        {
            for (int i = 0; i < _nullBuildRows.Count; i++)
            {
                BuildEntry e = _nullBuildRows[i];
                if (!_nullBuildPartition.TryAppend(_tempStore, [], e.Payload, e.OrderToken, e.ProvenanceHandle, out failure, _cancellation))
                {
                    return false;
                }
            }
        }
        finally
        {
            FreeEntryList(_nullBuildRows);
        }
        return _nullBuildPartition.TryAppend(_tempStore, [], payload, orderToken, provenanceHandle, out failure, _cancellation);
    }

    /// <summary>Seals the build phase before probing begins.</summary>
    public bool TryFinishBuild(out SqlFailure? failure)
    {
        failure = null;
        if (_spilledToPartitions && _buildPartitions is not null)
        {
            for (int p = 0; p < _buildPartitions.Length; p++)
            {
                if (!_buildPartitions[p].TrySealForRead(_tempStore!, _cancellation, out failure))
                {
                    return false;
                }
            }
        }
        if (_nullBuildPartition is not null && !_nullBuildPartition.TrySealForRead(_tempStore!, _cancellation, out failure))
        {
            return false;
        }
        _buildFinished = true;
        return true;
    }

    /// <summary>Probes one row from the probe (left) side against the built hash table or spills into matching partition.</summary>
    public bool TryProbeRow(
        ReadOnlySpan<NativeVariant> keys,
        ReadOnlySpan<NativeVariant> payload,
        long orderToken,
        uint provenanceHandle,
        Func<GraceJoinMatch, SqlFailure?> onMatch,
        out SqlFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(onMatch);
        failure = null;
        if (!_buildFinished)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "InvalidState", "GraceHashJoinOp.TryFinishBuild must be called before probing.");
            return false;
        }
        if (_probeFinished)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "InvalidState", "GraceHashJoinOp probe phase already finished.");
            return false;
        }
        if (_cancellation.IsCancellationRequested)
        {
            failure = SqlFailure.Canceled(SqlPhase.Open);
            return false;
        }

        bool hadPriorProbeRows = _probeRowCount > 0;
        _probeRowCount++;

        // 3VL NOT IN (T-SQL-28): if ANY build row had a NULL key, EVERY outer row evaluates to UNKNOWN -> 0 rows!
        if (_joinKind == LogicalJoinKind.Anti && _nullAwareAnti && _sawBuildNull)
        {
            return true;
        }

        if (HasAnyNull(keys))
        {
            // NULL probe key never matches any build row!
            // - INNER / SEMI / RIGHT: drop
            // - NullAwareAnti (NOT IN): NULL NOT IN (empty) is TRUE (Gate 4 B-3, r-sql-1/sub-in-quantified),
            //   NULL NOT IN (non-empty) is UNKNOWN -> drop!
            // - LEFT / standard ANTI (NOT EXISTS): emit unmatched left row!
            if (_joinKind == LogicalJoinKind.Left || (_joinKind == LogicalJoinKind.Anti && (!_nullAwareAnti || _buildRowCount == 0)))
            {
                NativeVariant[] payloadCopy = CopyArray(payload);
                try
                {
                    failure = onMatch(new GraceJoinMatch(true, payloadCopy, orderToken, provenanceHandle, false, [], 0, 0));
                    return failure is null;
                }
                finally
                {
                    ClearCells(payloadCopy);
                }
            }
            return true;
        }

        if (_usingSortMerge)
        {
            return _probeMergeSorter!.TryAdd(keys, payload, orderToken, provenanceHandle, out failure);
        }

        if (!RelationalHash.TryHashTuple(keys, _collation, _hashSeed, out ulong hash, _keySpecs))
        {
            // Gate 4 B-1 & B-2: cleanly transition resident OR partitioned state into sort-merge, preserving
            // RIGHT-join Matched flags if any earlier resident probe row already matched a build entry.
            bool trackPreMatched = _joinKind == LogicalJoinKind.Right && !_spilledToPartitions && hadPriorProbeRows;
            if (!TransitionToSortMerge(trackPreMatched, out failure))
            {
                return false;
            }
            return _probeMergeSorter!.TryAdd(keys, payload, orderToken, provenanceHandle, out failure);
        }

        if (_spilledToPartitions)
        {
            int part = (int)(hash % (ulong)_partitionCount);
            return _probePartitions![part].TryAppend(_tempStore!, keys, payload, orderToken, provenanceHandle, out failure, _cancellation);
        }

        // Resident probe!
        return ProbeResidentTable(_buckets, _entries, hash, keys, payload, orderToken, provenanceHandle, onMatch, out failure);
    }

    /// <summary>
    /// Completes the join, executing all spilled Grace-Hash partitions (or sort-merge fallback) and emitting any
    /// unmatched <c>RIGHT</c> build rows.
    /// </summary>
    public bool TryFinishProbe(Func<GraceJoinMatch, SqlFailure?> onMatch, out SqlFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(onMatch);
        failure = null;
        _probeFinished = true;

        if (_joinKind == LogicalJoinKind.Anti && _nullAwareAnti && _sawBuildNull)
        {
            return true;
        }

        if (_usingSortMerge)
        {
            if (_buildMergeSorter!.ResidentCount > 0 && !_buildMergeSorter.TryFlushResidentRun(out failure))
            {
                return false;
            }
            if (_probeMergeSorter!.ResidentCount > 0 && !_probeMergeSorter.TryFlushResidentRun(out failure))
            {
                return false;
            }
            if (!ExecuteSortMergeJoin(_buildMergeSorter, _probeMergeSorter, _trackPreMatchedRight, onMatch, out failure))
            {
                return false;
            }
            return EmitUnmatchedNullBuildRows(onMatch, out failure);
        }

        if (!_spilledToPartitions)
        {
            if (_joinKind == LogicalJoinKind.Right)
            {
                for (int i = 0; i < _entries.Count; i++)
                {
                    if (!_entries[i].Matched)
                    {
                        BuildEntry e = _entries[i];
                        failure = onMatch(new GraceJoinMatch(false, [], 0, 0, true, e.Payload, e.OrderToken, e.ProvenanceHandle));
                        if (failure is not null) return false;
                    }
                }
                return EmitUnmatchedNullBuildRows(onMatch, out failure);
            }
            return true;
        }

        // Seal all probe partition write buffers before executing partitions so write buffers return to ArrayPool early.
        for (int p = 0; p < _partitionCount; p++)
        {
            if (!_probePartitions![p].TrySealForRead(_tempStore!, _cancellation, out failure))
            {
                return false;
            }
        }

        // Partitioned Grace-Hash execution: process each partition p = 0..P-1 in bounded memory!
        for (int p = 0; p < _partitionCount; p++)
        {
            if (_cancellation.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                return false;
            }
            PartitionStream bPart = _buildPartitions![p];
            PartitionStream pPart = _probePartitions![p];
            if (!ExecuteSpilledPartition(bPart, pPart, depth: 1, partId: p, onMatch, out failure))
            {
                return false;
            }
            // Release partition temp files immediately once processed to keep temp disk footprint minimal!
            bPart.Dispose(_tempStore!);
            pPart.Dispose(_tempStore!);
        }

        return EmitUnmatchedNullBuildRows(onMatch, out failure);
    }

    private bool ExecuteSpilledPartition(
        PartitionStream buildPart,
        PartitionStream probePart,
        int depth,
        int partId,
        Func<GraceJoinMatch, SqlFailure?> onMatch,
        out SqlFailure? failure)
    {
        failure = null;

        // Fast short-circuit when one side of the partition is empty!
        if (buildPart.RecordCount == 0)
        {
            if (probePart.RecordCount == 0)
            {
                return true;
            }
            if (_joinKind is LogicalJoinKind.Left or LogicalJoinKind.Anti)
            {
                return probePart.TryReadAll(_tempStore!, _keyCount, _probePayloadCount,
                    (_, payload, tok, prov) => onMatch(new GraceJoinMatch(true, payload, tok, prov, false, [], 0, 0)),
                    out failure, _cancellation);
            }
            return true;
        }
        if (probePart.RecordCount == 0)
        {
            if (_joinKind == LogicalJoinKind.Right)
            {
                return buildPart.TryReadAll(_tempStore!, _keyCount, _buildPayloadCount,
                    (_, payload, tok, prov) => onMatch(new GraceJoinMatch(false, [], 0, 0, true, payload, tok, prov)),
                    out failure, _cancellation);
            }
            return true;
        }

        ulong saltedSeed = RelationalHash.Mix64(_hashSeed ^ (((ulong)depth * 0x9E3779B97F4A7C15UL) + ((ulong)(partId + 1) * 0xBF58476D1CE4E5B9UL)));
        int[] partBuckets = [];
        int[] partTails = [];
        BudgetLease partBucketsLease = default;
        var partEntries = new List<BuildEntry>();
        bool fitInMemory = true;
        bool hashDomainFailed = false;

        try
        {
            int initCap = 16;
            if (_budget.TryReserve(BudgetAccount.OperatorState, initCap * BucketSlotBytes * 2L, out partBucketsLease))
            {
                partBuckets = new int[initCap];
                partTails = new int[initCap];
                Array.Fill(partBuckets, -1);
                Array.Fill(partTails, -1);
            }
            else
            {
                fitInMemory = false;
            }

            if (fitInMemory)
            {
                // Gate 4 m-2: stop reading immediately as soon as fitInMemory flips false!
                bool readOk = buildPart.TryReadAll(_tempStore!, _keyCount, _buildPayloadCount, (keys, payload, tok, prov) =>
                {
                    if (!RelationalHash.TryHashTuple(keys, _collation, saltedSeed, out ulong h, _keySpecs))
                    {
                        hashDomainFailed = true;
                        fitInMemory = false;
                        return null;
                    }
                    if (!TryInsertIntoTable(ref partBuckets, ref partTails, ref partBucketsLease, partEntries, h, keys, payload, tok, prov))
                    {
                        fitInMemory = false;
                    }
                    return null;
                }, out failure, shouldStop: () => !fitInMemory, cancellation: _cancellation);
                if (!readOk)
                {
                    return false;
                }
            }

            if (fitInMemory)
            {
                bool probeOk = probePart.TryReadAll(_tempStore!, _keyCount, _probePayloadCount, (keys, payload, tok, prov) =>
                {
                    if (!RelationalHash.TryHashTuple(keys, _collation, saltedSeed, out ulong h, _keySpecs))
                    {
                        return SqlFailure.Open(SqlPhase.Open, "NotModelled.HashDomain", "Probe key hash failed inside Grace-Hash partition.");
                    }
                    return ProbeResidentTable(partBuckets, partEntries, h, keys, payload, tok, prov, onMatch, out SqlFailure? pf)
                        ? null
                        : pf;
                }, out failure, _cancellation);
                if (!probeOk)
                {
                    return false;
                }

                if (_joinKind == LogicalJoinKind.Right)
                {
                    for (int i = 0; i < partEntries.Count; i++)
                    {
                        if (!partEntries[i].Matched)
                        {
                            BuildEntry e = partEntries[i];
                            failure = onMatch(new GraceJoinMatch(false, [], 0, 0, true, e.Payload, e.OrderToken, e.ProvenanceHandle));
                            if (failure is not null) return false;
                        }
                    }
                }
                return true;
            }
        }
        finally
        {
            FreeEntryList(partEntries);
            _budget.Release(ref partBucketsLease);
        }

        // Gate 4 m-2: if hash domain failed, jump directly to sort-merge instead of attempting sub-partitioning!
        if (!hashDomainFailed && depth < MaxRecursionDepth)
        {
            int subP = Math.Min(_partitionCount, 8);
            var subBuild = new PartitionStream[subP];
            var subProbe = new PartitionStream[subP];
            try
            {
                for (int i = 0; i < subP; i++)
                {
                    TempFileOwner bo = _tempStore!.RegisterFile($"ghj-b-d{depth + 1}-p{partId}-{i}");
                    subBuild[i] = new PartitionStream(bo);
                    if (!_tempStore.TryCreateFile(bo, out failure)) return false;

                    TempFileOwner po = _tempStore.RegisterFile($"ghj-p-d{depth + 1}-p{partId}-{i}");
                    subProbe[i] = new PartitionStream(po);
                    if (!_tempStore.TryCreateFile(po, out failure)) return false;
                }

                if (!buildPart.TryReadAll(_tempStore!, _keyCount, _buildPayloadCount, (keys, payload, tok, prov) =>
                {
                    if (!RelationalHash.TryHashTuple(keys, _collation, saltedSeed, out ulong h, _keySpecs))
                    {
                        return SqlFailure.Open(SqlPhase.Open, "NotModelled.HashDomain", "Unhashable key during Grace-Hash sub-partitioning.");
                    }
                    int sp = (int)(h % (ulong)subP);
                    return subBuild[sp].TryAppend(_tempStore!, keys, payload, tok, prov, out SqlFailure? wf, _cancellation) ? null : wf;
                }, out failure, _cancellation))
                {
                    return false;
                }

                if (!probePart.TryReadAll(_tempStore!, _keyCount, _probePayloadCount, (keys, payload, tok, prov) =>
                {
                    if (!RelationalHash.TryHashTuple(keys, _collation, saltedSeed, out ulong h, _keySpecs))
                    {
                        return SqlFailure.Open(SqlPhase.Open, "NotModelled.HashDomain", "Unhashable key during Grace-Hash sub-partitioning.");
                    }
                    int sp = (int)(h % (ulong)subP);
                    return subProbe[sp].TryAppend(_tempStore!, keys, payload, tok, prov, out SqlFailure? wf, _cancellation) ? null : wf;
                }, out failure, _cancellation))
                {
                    return false;
                }

                for (int i = 0; i < subP; i++)
                {
                    if (!subBuild[i].TrySealForRead(_tempStore!, _cancellation, out failure)
                        || !subProbe[i].TrySealForRead(_tempStore!, _cancellation, out failure))
                    {
                        return false;
                    }
                }

                for (int i = 0; i < subP; i++)
                {
                    if (!ExecuteSpilledPartition(subBuild[i], subProbe[i], depth + 1, partId * 16 + i, onMatch, out failure))
                    {
                        return false;
                    }
                    subBuild[i].Dispose(_tempStore!);
                    subProbe[i].Dispose(_tempStore!);
                }
                return true;
            }
            finally
            {
                for (int i = 0; i < subP; i++)
                {
                    subBuild[i]?.Dispose(_tempStore!);
                    subProbe[i]?.Dispose(_tempStore!);
                }
            }
        }

        // Max recursion depth reached (extreme key skew) or unhashable domain: bounded-memory ExternalMergeSort sort-merge join!
        return ExecuteSortMergeOnPartitions(buildPart, probePart, onMatch, out failure);
    }

    private bool ExecuteSortMergeOnPartitions(
        PartitionStream buildPart,
        PartitionStream probePart,
        Func<GraceJoinMatch, SqlFailure?> onMatch,
        out SqlFailure? failure)
    {
        failure = null;

        _tracker?.RecordContinuation(
            PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
            _operatorId,
            oldSegmentId: $"grace-hj-partition:{_operatorId}",
            newSegmentId: $"sort-merge-skew-fallback:{_operatorId}",
            cause: "Extreme key skew exceeded Grace-Hash recursion depth; switched partition to ExternalMergeSort sort-merge join",
            acceptedSemanticFrontier: _buildRowCount,
            retainedInputReceipt: $"build={buildPart.RecordCount},probe={probePart.RecordCount}");

        // Under tight budgets (< 2048 B), sort buildPart completely into one sequential sorted PartitionStream
        // and release bSort/bCur BEFORE sorting probePart, so both ExternalMergeSorts get 100% of _budget!
        if (_budget.OrdinaryLimitBytes < 2048)
        {
            TempFileOwner sortedOwner = _tempStore!.RegisterFile("ghj-sorted-build");
            if (!_tempStore.TryCreateFile(sortedOwner, out failure))
            {
                _tempStore.TryCloseAndDelete(sortedOwner, out _);
                return false;
            }
            var sortedBuild = new PartitionStream(sortedOwner);
            try
            {
                using (var bSort = new ExternalMergeSort(_comparer, _keyCount, _buildPayloadCount, _budget, _tempStore!, _options, tieSign: 1, cancellation: _cancellation))
                {
                    if (!buildPart.TryReadAll(_tempStore!, _keyCount, _buildPayloadCount,
                        (keys, payload, tok, prov) => bSort.TryAdd(keys, payload, tok, prov, out SqlFailure? af) ? null : af,
                        out failure, _cancellation))
                    {
                        return false;
                    }
                    if (!bSort.TryFinish(out SortMergeCursor? bCur, out failure) || bCur is null)
                    {
                        return false;
                    }
                    using (bCur)
                    {
                        while (bCur.TryNext(out SortSpillRecord rec, out failure))
                        {
                            try
                            {
                                if (!sortedBuild.TryAppend(_tempStore!, rec.KeyCells, rec.PayloadCells, rec.OrderToken, rec.ProvenanceHandle, out failure, _cancellation))
                                {
                                    return false;
                                }
                            }
                            finally
                            {
                                rec.Dispose();
                            }
                        }
                        if (failure is not null) return false;
                    }
                }
                if (!sortedBuild.TrySealForRead(_tempStore!, _cancellation, out failure))
                {
                    return false;
                }

                using var pSort = new ExternalMergeSort(_comparer, _keyCount, _probePayloadCount, _budget, _tempStore!, _options, tieSign: 1, cancellation: _cancellation);
                if (!probePart.TryReadAll(_tempStore!, _keyCount, _probePayloadCount,
                    (keys, payload, tok, prov) => pSort.TryAdd(keys, payload, tok, prov, out SqlFailure? af) ? null : af,
                    out failure, _cancellation))
                {
                    return false;
                }
                if (!pSort.TryFinish(out SortMergeCursor? pCur, out failure) || pCur is null)
                {
                    return false;
                }
                using (pCur)
                using (var bReader = new SortedPartitionCursor(sortedBuild, _tempStore!, _keyCount, _buildPayloadCount, _cancellation))
                {
                    return ExecuteSortMergeJoinCore(bReader, new SortMergeCursorAdapter(pCur), trackPreMatchedRight: false, onMatch, out failure);
                }
            }
            finally
            {
                _retiredSpillWriteBytes += (long)sortedBuild.ByteLength;
                _retiredSpillReadBytes += (long)sortedBuild.BytesRead;
                sortedBuild.Dispose(_tempStore!);
            }
        }

        using var bSortNorm = new ExternalMergeSort(_comparer, _keyCount, _buildPayloadCount, _budget, _tempStore!, _options, tieSign: 1, cancellation: _cancellation);
        using var pSortNorm = new ExternalMergeSort(_comparer, _keyCount, _probePayloadCount, _budget, _tempStore!, _options, tieSign: 1, cancellation: _cancellation);

        if (!buildPart.TryReadAll(_tempStore!, _keyCount, _buildPayloadCount,
            (keys, payload, tok, prov) => bSortNorm.TryAdd(keys, payload, tok, prov, out SqlFailure? af) ? null : af,
            out failure, _cancellation))
        {
            return false;
        }
        if (bSortNorm.ResidentCount > 0 && !bSortNorm.TryFlushResidentRun(out failure))
        {
            return false;
        }
        if (!probePart.TryReadAll(_tempStore!, _keyCount, _probePayloadCount,
            (keys, payload, tok, prov) => pSortNorm.TryAdd(keys, payload, tok, prov, out SqlFailure? af) ? null : af,
            out failure, _cancellation))
        {
            return false;
        }
        if (pSortNorm.ResidentCount > 0 && !pSortNorm.TryFlushResidentRun(out failure))
        {
            return false;
        }

        return ExecuteSortMergeJoin(bSortNorm, pSortNorm, trackPreMatchedRight: false, onMatch, out failure);
    }

    private interface ISortedRecordSource
    {
        bool TryNext(out SortSpillRecord record, out SqlFailure? failure);
    }

    private sealed class SortMergeCursorAdapter(SortMergeCursor cursor) : ISortedRecordSource
    {
        public bool TryNext(out SortSpillRecord record, out SqlFailure? failure) => cursor.TryNext(out record, out failure);
    }

    private sealed class SortedPartitionCursor : ISortedRecordSource, IDisposable
    {
        private readonly PartitionStream _stream;
        private readonly ISqlTempStore _store;
        private readonly int _keyCount;
        private readonly int _payloadCount;
        private readonly CancellationToken _cancellation;
        private byte[]? _readBuf;
        private ulong _filePos;
        private int _bufPos;
        private int _bufEnd;
        private ulong _recordOffset;

        public SortedPartitionCursor(PartitionStream stream, ISqlTempStore store, int keyCount, int payloadCount, CancellationToken cancellation)
        {
            _stream = stream;
            _store = store;
            _keyCount = keyCount;
            _payloadCount = payloadCount;
            _cancellation = cancellation;
            _readBuf = stream.ByteLength > 0 ? ArrayPool<byte>.Shared.Rent(PartitionStream.IoBufferSize) : null;
        }

        public bool TryNext(out SortSpillRecord record, out SqlFailure? failure)
        {
            record = default;
            failure = null;
            if (_readBuf is null || _recordOffset >= _stream.ByteLength)
            {
                return false;
            }
            if (_cancellation.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                return false;
            }

            int available = _bufEnd - _bufPos;
            if (available < TempRecordCodec.HeaderBytes)
            {
                if (available > 0 && _bufPos > 0)
                {
                    Buffer.BlockCopy(_readBuf, _bufPos, _readBuf, 0, available);
                }
                _bufPos = 0;
                _bufEnd = available;
                int toRead = (int)Math.Min((ulong)(PartitionStream.IoBufferSize - _bufEnd), _stream.ByteLength - _filePos);
                if (_bufEnd + toRead < TempRecordCodec.HeaderBytes)
                {
                    failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.CorruptJoinPartition", "Truncated sorted partition header.");
                    return false;
                }
                if (!TempStoreIo.TryReadExact(_store, _stream.Owner, _filePos, _readBuf.AsMemory(_bufEnd, toRead), _cancellation, out failure))
                {
                    return false;
                }
                _filePos += (ulong)toRead;
                _bufEnd += toRead;
                available = _bufEnd;
            }

            uint totalLen = BinaryPrimitives.ReadUInt32LittleEndian(_readBuf.AsSpan(_bufPos, TempRecordCodec.HeaderBytes));
            if (totalLen < TempRecordCodec.HeaderBytes || totalLen > _stream.ByteLength - _recordOffset)
            {
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.CorruptJoinPartition", $"Invalid sorted partition frame length {totalLen}.");
                return false;
            }

            NativeVariant[] keys = _keyCount == 0 ? [] : new NativeVariant[_keyCount];
            NativeVariant[] payload = _payloadCount == 0 ? [] : new NativeVariant[_payloadCount];
            TempRecordHeader hdr;

            if (totalLen <= (uint)PartitionStream.IoBufferSize)
            {
                if (available < (int)totalLen)
                {
                    if (available > 0 && _bufPos > 0)
                    {
                        Buffer.BlockCopy(_readBuf, _bufPos, _readBuf, 0, available);
                    }
                    _bufPos = 0;
                    _bufEnd = available;
                    int toRead = (int)Math.Min((ulong)(PartitionStream.IoBufferSize - _bufEnd), _stream.ByteLength - _filePos);
                    if (_bufEnd + toRead < (int)totalLen)
                    {
                        failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.CorruptJoinPartition", "Truncated sorted partition frame.");
                        return false;
                    }
                    if (!TempStoreIo.TryReadExact(_store, _stream.Owner, _filePos, _readBuf.AsMemory(_bufEnd, toRead), _cancellation, out failure))
                    {
                        return false;
                    }
                    _filePos += (ulong)toRead;
                    _bufEnd += toRead;
                }
                ReadOnlySpan<byte> frameSpan = _readBuf.AsSpan(_bufPos, (int)totalLen);
                _bufPos += (int)totalLen;
                if (!TempRecordCodec.TryDecode(frameSpan, keys, payload, out hdr, out _, out failure, expectedKeyDescriptorId: JoinRecordKeyDescriptorId))
                {
                    return false;
                }
            }
            else
            {
                int frameLen = (int)totalLen;
                byte[] oversized = ArrayPool<byte>.Shared.Rent(frameLen);
                try
                {
                    int copied = available;
                    if (copied > 0) Buffer.BlockCopy(_readBuf, _bufPos, oversized, 0, copied);
                    _bufPos = 0;
                    _bufEnd = 0;
                    int remaining = frameLen - copied;
                    if (!TempStoreIo.TryReadExact(_store, _stream.Owner, _filePos, oversized.AsMemory(copied, remaining), _cancellation, out failure))
                    {
                        return false;
                    }
                    _filePos += (ulong)remaining;
                    if (!TempRecordCodec.TryDecode(oversized.AsSpan(0, frameLen), keys, payload, out hdr, out _, out failure, expectedKeyDescriptorId: JoinRecordKeyDescriptorId))
                    {
                        return false;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(oversized);
                }
            }

            _recordOffset += totalLen;
            record = new SortSpillRecord
            {
                KeyCells = keys,
                PayloadCells = payload,
                OrderToken = hdr.OrderToken,
                ProvenanceHandle = hdr.ProvenanceHandle,
            };
            return true;
        }

        public void Dispose()
        {
            if (_readBuf is not null)
            {
                ArrayPool<byte>.Shared.Return(_readBuf);
                _readBuf = null;
            }
        }
    }

    private bool ExecuteSortMergeJoin(
        ExternalMergeSort buildSorter,
        ExternalMergeSort probeSorter,
        bool trackPreMatchedRight,
        Func<GraceJoinMatch, SqlFailure?> onMatch,
        out SqlFailure? failure)
    {
        failure = null;
        SortMergeCursor? bCur;
        SortMergeCursor? pCur;
        if (probeSorter.SpilledRunCount > buildSorter.SpilledRunCount)
        {
            if (!probeSorter.TryFinish(out pCur, out failure) || pCur is null)
            {
                return false;
            }
            if (!buildSorter.TryFinish(out bCur, out failure) || bCur is null)
            {
                pCur.Dispose();
                return false;
            }
        }
        else
        {
            if (!buildSorter.TryFinish(out bCur, out failure) || bCur is null)
            {
                return false;
            }
            if (!probeSorter.TryFinish(out pCur, out failure) || pCur is null)
            {
                bCur.Dispose();
                return false;
            }
        }
        using (bCur)
        using (pCur)
        {
            return ExecuteSortMergeJoinCore(new SortMergeCursorAdapter(bCur), new SortMergeCursorAdapter(pCur), trackPreMatchedRight, onMatch, out failure);
        }
    }

    private bool ExecuteSortMergeJoinCore(
        ISortedRecordSource bCur,
        ISortedRecordSource pCur,
        bool trackPreMatchedRight,
        Func<GraceJoinMatch, SqlFailure?> onMatch,
        out SqlFailure? failure)
    {
        failure = null;
        {
            {
                bool hasB = bCur.TryNext(out SortSpillRecord curB, out failure);
                if (failure is not null) return false;
                bool hasP = pCur.TryNext(out SortSpillRecord curP, out failure);
                if (failure is not null) { if (hasB) curB.Dispose(); return false; }

                try
                {
                    while (hasB && hasP)
                    {
                        if (!_comparer.TryCompare(curP.KeyCells, curB.KeyCells, out int cmp, out failure))
                        {
                            return false;
                        }
                        if (cmp < 0)
                        {
                            // Probe key < Build key -> unmatched probe row!
                            if (_joinKind is LogicalJoinKind.Left or LogicalJoinKind.Anti)
                            {
                                failure = onMatch(new GraceJoinMatch(true, curP.PayloadCells, curP.OrderToken, curP.ProvenanceHandle, false, [], 0, 0));
                                if (failure is not null) return false;
                            }
                            curP.Dispose();
                            hasP = pCur.TryNext(out curP, out failure);
                            if (failure is not null) return false;
                        }
                        else if (cmp > 0)
                        {
                            // Build key < Probe key -> unmatched build row!
                            if (_joinKind == LogicalJoinKind.Right && !IsPreMatchedBuild(curB, trackPreMatchedRight))
                            {
                                failure = onMatch(new GraceJoinMatch(false, [], 0, 0, true, BuildPayloadSlice(curB.PayloadCells), curB.OrderToken, curB.ProvenanceHandle));
                                if (failure is not null) return false;
                            }
                            curB.Dispose();
                            hasB = bCur.TryNext(out curB, out failure);
                            if (failure is not null) return false;
                        }
                        else
                        {
                            // Matching key group! Gate 4 M-1: Semi/Anti buffer at most 1 row; Inner/Left/Right
                            // budget buildGroup and spill extreme equal-key groups to a temporary PartitionStream.
                            var buildGroup = new List<SortSpillRecord>(1);
                            PartitionStream? spilledBuildGroup = null;
                            BudgetLease groupLease = default;
                            long groupBytes = 0;
                            NativeVariant[] groupKey = CopyArray(curB.KeyCells);
                            hasB = false;
                            bool semiOrAnti = _joinKind is LogicalJoinKind.Semi or LogicalJoinKind.Anti;
                            try
                            {
                                if (semiOrAnti)
                                {
                                    buildGroup.Add(curB);
                                }
                                else
                                {
                                    long firstBytes = PerEntryOverheadBytes + TempRecordCodec.EstimateOwnedBytes(BuildPayloadSlice(curB.PayloadCells));
                                    if (_budget.TryReserve(BudgetAccount.RowValueOwners, firstBytes, out groupLease))
                                    {
                                        groupBytes = firstBytes;
                                        buildGroup.Add(curB);
                                    }
                                    else if (!TrySpillBuildGroupAndAdd(ref spilledBuildGroup, buildGroup, ref groupLease, curB, out failure))
                                    {
                                        curB.Dispose();
                                        return false;
                                    }
                                }

                                while (bCur.TryNext(out SortSpillRecord nextB, out failure))
                                {
                                    if (!_comparer.TryAreSqlKeysEqual(groupKey, nextB.KeyCells, out bool sameB, out failure))
                                    {
                                        nextB.Dispose();
                                        return false;
                                    }
                                    if (sameB)
                                    {
                                        if (semiOrAnti)
                                        {
                                            // Semi only needs 1 matching build witness; Anti needs none!
                                            nextB.Dispose();
                                        }
                                        else if (spilledBuildGroup is not null)
                                        {
                                            bool appended = spilledBuildGroup.TryAppend(_tempStore!, [], BuildPayloadSlice(nextB.PayloadCells), nextB.OrderToken, nextB.ProvenanceHandle, out failure, _cancellation);
                                            nextB.Dispose();
                                            if (!appended) return false;
                                        }
                                        else
                                        {
                                            long rowBytes = PerEntryOverheadBytes + TempRecordCodec.EstimateOwnedBytes(BuildPayloadSlice(nextB.PayloadCells));
                                            if (_budget.TryResize(ref groupLease, groupBytes + rowBytes))
                                            {
                                                groupBytes += rowBytes;
                                                buildGroup.Add(nextB);
                                            }
                                            else if (!TrySpillBuildGroupAndAdd(ref spilledBuildGroup, buildGroup, ref groupLease, nextB, out failure))
                                            {
                                                nextB.Dispose();
                                                return false;
                                            }
                                        }
                                    }
                                    else
                                    {
                                        curB = nextB;
                                        hasB = true;
                                        break;
                                    }
                                }
                                if (failure is not null) return false;

                                // Stream all probe rows matching groupKey against buildGroup / spilledBuildGroup
                                while (hasP)
                                {
                                    if (!_comparer.TryAreSqlKeysEqual(groupKey, curP.KeyCells, out bool sameP, out failure))
                                    {
                                        return false;
                                    }
                                    if (!sameP)
                                    {
                                        break;
                                    }
                                    if (_joinKind == LogicalJoinKind.Semi)
                                    {
                                        SortSpillRecord b0 = buildGroup[0];
                                        failure = onMatch(new GraceJoinMatch(true, curP.PayloadCells, curP.OrderToken, curP.ProvenanceHandle, true, BuildPayloadSlice(b0.PayloadCells), b0.OrderToken, b0.ProvenanceHandle));
                                        if (failure is not null) return false;
                                    }
                                    else if (_joinKind != LogicalJoinKind.Anti)
                                    {
                                        if (spilledBuildGroup is not null)
                                        {
                                            NativeVariant[] probeCells = curP.PayloadCells;
                                            long pTok = curP.OrderToken;
                                            uint pProv = curP.ProvenanceHandle;
                                            if (!spilledBuildGroup.TryReadAll(
                                                _tempStore!,
                                                keyCount: 0,
                                                payloadCount: _buildPayloadCount,
                                                (_, bPayload, bTok, bProv) => onMatch(new GraceJoinMatch(true, probeCells, pTok, pProv, true, bPayload, bTok, bProv)),
                                                out failure,
                                                _cancellation))
                                            {
                                                return false;
                                            }
                                        }
                                        else
                                        {
                                            for (int bi = 0; bi < buildGroup.Count; bi++)
                                            {
                                                SortSpillRecord bg = buildGroup[bi];
                                                failure = onMatch(new GraceJoinMatch(true, curP.PayloadCells, curP.OrderToken, curP.ProvenanceHandle, true, BuildPayloadSlice(bg.PayloadCells), bg.OrderToken, bg.ProvenanceHandle));
                                                if (failure is not null) return false;
                                            }
                                        }
                                    }
                                    curP.Dispose();
                                    hasP = pCur.TryNext(out curP, out failure);
                                    if (failure is not null) return false;
                                }
                            }
                            finally
                            {
                                ClearCells(groupKey);
                                for (int bi = 0; bi < buildGroup.Count; bi++)
                                {
                                    buildGroup[bi].Dispose();
                                }
                                _budget.Release(ref groupLease);
                                if (spilledBuildGroup is not null && _tempStore is not null)
                                {
                                    spilledBuildGroup.Dispose(_tempStore);
                                }
                            }
                        }
                    }

                    // Drain remaining unmatched probe rows (LEFT / ANTI)
                    while (hasP)
                    {
                        if (_joinKind is LogicalJoinKind.Left or LogicalJoinKind.Anti)
                        {
                            failure = onMatch(new GraceJoinMatch(true, curP.PayloadCells, curP.OrderToken, curP.ProvenanceHandle, false, [], 0, 0));
                            if (failure is not null) return false;
                        }
                        curP.Dispose();
                        hasP = pCur.TryNext(out curP, out failure);
                        if (failure is not null) return false;
                    }

                    // Drain remaining unmatched build rows (RIGHT)
                    while (hasB)
                    {
                        if (_joinKind == LogicalJoinKind.Right && !IsPreMatchedBuild(curB, trackPreMatchedRight))
                        {
                            failure = onMatch(new GraceJoinMatch(false, [], 0, 0, true, BuildPayloadSlice(curB.PayloadCells), curB.OrderToken, curB.ProvenanceHandle));
                            if (failure is not null) return false;
                        }
                        curB.Dispose();
                        hasB = bCur.TryNext(out curB, out failure);
                        if (failure is not null) return false;
                    }

                    return true;
                }
                finally
                {
                    if (hasB) curB.Dispose();
                    if (hasP) curP.Dispose();
                }
            }
        }
    }

    private NativeVariant[] BuildPayloadSlice(NativeVariant[] cells) =>
        cells.Length > _buildPayloadCount ? cells[.._buildPayloadCount] : cells;

    private bool IsPreMatchedBuild(in SortSpillRecord rec, bool trackPreMatchedRight) =>
        trackPreMatchedRight && rec.PayloadCells.Length > _buildPayloadCount && rec.PayloadCells[_buildPayloadCount].Int64 != 0;

    private bool TrySpillBuildGroupAndAdd(
        ref PartitionStream? spilledBuildGroup,
        List<SortSpillRecord> buildGroup,
        ref BudgetLease groupLease,
        SortSpillRecord incoming,
        out SqlFailure? failure)
    {
        failure = null;
        if (_tempStore is null)
        {
            failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", $"Sort-merge equal-key build group exceeded budget ({_budget.OrdinaryLimitBytes} bytes) without ISqlTempStore.");
            return false;
        }
        if (spilledBuildGroup is null)
        {
            TempFileOwner owner = _tempStore.RegisterFile("ghj-sm-group");
            if (!_tempStore.TryCreateFile(owner, out failure))
            {
                _tempStore.TryCloseAndDelete(owner, out _);
                return false;
            }
            spilledBuildGroup = new PartitionStream(owner);
            try
            {
                for (int i = 0; i < buildGroup.Count; i++)
                {
                    SortSpillRecord r = buildGroup[i];
                    if (!spilledBuildGroup.TryAppend(_tempStore, [], BuildPayloadSlice(r.PayloadCells), r.OrderToken, r.ProvenanceHandle, out failure, _cancellation))
                    {
                        return false;
                    }
                }
            }
            finally
            {
                for (int i = 0; i < buildGroup.Count; i++)
                {
                    buildGroup[i].Dispose();
                }
                buildGroup.Clear();
                _budget.Release(ref groupLease);
            }
        }
        bool ok = spilledBuildGroup.TryAppend(_tempStore, [], BuildPayloadSlice(incoming.PayloadCells), incoming.OrderToken, incoming.ProvenanceHandle, out failure, _cancellation);
        incoming.Dispose();
        return ok;
    }

    private bool ProbeResidentTable(
        int[] buckets,
        List<BuildEntry> entries,
        ulong hash,
        ReadOnlySpan<NativeVariant> probeKeys,
        ReadOnlySpan<NativeVariant> probePayload,
        long probeOrderToken,
        uint probeProv,
        Func<GraceJoinMatch, SqlFailure?> onMatch,
        out SqlFailure? failure)
    {
        failure = null;
        bool matchedAny = false;
        NativeVariant[]? probePayloadCopy = null;

        if (buckets.Length > 0)
        {
            int bucketIdx = (int)(hash & (ulong)(buckets.Length - 1));
            for (int idx = buckets[bucketIdx]; idx >= 0; )
            {
                BuildEntry e = entries[idx];
                int next = e.NextInBucket;
                if (e.Hash == hash)
                {
                    if (!_comparer.TryAreSqlKeysEqual(e.Keys, probeKeys, out bool eq, out failure))
                    {
                        if (probePayloadCopy is not null) ClearCells(probePayloadCopy);
                        return false;
                    }
                    if (eq)
                    {
                        matchedAny = true;
                        if (_joinKind == LogicalJoinKind.Right && !e.Matched)
                        {
                            e.Matched = true;
                            entries[idx] = e;
                        }
                        if (_joinKind == LogicalJoinKind.Anti)
                        {
                            if (probePayloadCopy is not null) ClearCells(probePayloadCopy);
                            return true; // Matched -> suppress in ANTI join!
                        }
                        probePayloadCopy ??= CopyArray(probePayload);
                        failure = onMatch(new GraceJoinMatch(true, probePayloadCopy, probeOrderToken, probeProv, true, e.Payload, e.OrderToken, e.ProvenanceHandle));
                        if (failure is not null)
                        {
                            ClearCells(probePayloadCopy);
                            return false;
                        }
                        if (_joinKind == LogicalJoinKind.Semi)
                        {
                            ClearCells(probePayloadCopy);
                            return true; // Emit once in SEMI join!
                        }
                    }
                }
                idx = next;
            }
        }

        if (!matchedAny && _joinKind is LogicalJoinKind.Left or LogicalJoinKind.Anti)
        {
            probePayloadCopy ??= CopyArray(probePayload);
            failure = onMatch(new GraceJoinMatch(true, probePayloadCopy, probeOrderToken, probeProv, false, [], 0, 0));
            ClearCells(probePayloadCopy);
            return failure is null;
        }

        if (probePayloadCopy is not null)
        {
            ClearCells(probePayloadCopy);
        }
        return true;
    }

    private bool TryInsertResidentBuild(
        ulong hash,
        ReadOnlySpan<NativeVariant> keys,
        ReadOnlySpan<NativeVariant> payload,
        long orderToken,
        uint provenanceHandle) =>
        TryInsertIntoTable(ref _buckets, ref _bucketTails, ref _bucketsLease, _entries, hash, keys, payload, orderToken, provenanceHandle);

    private bool TryInsertIntoTable(
        ref int[] buckets,
        ref int[] bucketTails,
        ref BudgetLease bucketsLease,
        List<BuildEntry> entries,
        ulong hash,
        ReadOnlySpan<NativeVariant> keys,
        ReadOnlySpan<NativeVariant> payload,
        long orderToken,
        uint provenanceHandle)
    {
        if (buckets.Length == 0)
        {
            return false;
        }
        // Grow bucket directory if load factor > 0.75
        if (entries.Count >= (buckets.Length * 3) / 4)
        {
            int newCap = buckets.Length * 2;
            long newBytes = newCap * BucketSlotBytes * 2L;
            if (!_budget.TryResize(ref bucketsLease, newBytes))
            {
                return false;
            }
            var newBuckets = new int[newCap];
            var newTails = new int[newCap];
            Array.Fill(newBuckets, -1);
            Array.Fill(newTails, -1);
            int mask = newCap - 1;
            for (int i = 0; i < entries.Count; i++)
            {
                BuildEntry ex = entries[i];
                ex.NextInBucket = -1;
                entries[i] = ex;
                int bi = (int)(ex.Hash & (ulong)mask);
                if (newBuckets[bi] < 0)
                {
                    newBuckets[bi] = i;
                    newTails[bi] = i;
                }
                else
                {
                    int tailIdx = newTails[bi];
                    BuildEntry tail = entries[tailIdx];
                    tail.NextInBucket = i;
                    entries[tailIdx] = tail;
                    newTails[bi] = i;
                }
            }
            buckets = newBuckets;
            bucketTails = newTails;
        }

        long entryBytes = PerEntryOverheadBytes + TempRecordCodec.EstimateOwnedBytes(keys) + TempRecordCodec.EstimateOwnedBytes(payload);
        if (!_budget.TryReserve(BudgetAccount.RowValueOwners, entryBytes, out BudgetLease entryLease))
        {
            return false;
        }

        int bIdx = (int)(hash & (ulong)(buckets.Length - 1));
        int newIndex = entries.Count;
        entries.Add(new BuildEntry
        {
            Hash = hash,
            NextInBucket = -1,
            Keys = CopyArray(keys),
            Payload = CopyArray(payload),
            OrderToken = orderToken,
            ProvenanceHandle = provenanceHandle,
            Matched = false,
            Lease = entryLease,
        });
        if (buckets[bIdx] < 0)
        {
            buckets[bIdx] = newIndex;
            bucketTails[bIdx] = newIndex;
        }
        else
        {
            int tailIdx = bucketTails[bIdx];
            BuildEntry tail = entries[tailIdx];
            tail.NextInBucket = newIndex;
            entries[tailIdx] = tail;
            bucketTails[bIdx] = newIndex;
        }
        return true;
    }

    private bool TransitionToPartitionsAndAddBuild(
        ulong currentHash,
        ReadOnlySpan<NativeVariant> keys,
        ReadOnlySpan<NativeVariant> payload,
        long orderToken,
        uint provenanceHandle,
        out SqlFailure? failure)
    {
        failure = null;
        if (_tempStore is null)
        {
            failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", $"GraceHashJoinOp exceeded budget ({_budget.OrdinaryLimitBytes} bytes) without ISqlTempStore.");
            return false;
        }

        // Gate 4 m-3: initialize all partition streams safely before flipping _spilledToPartitions = true!
        var buildParts = new PartitionStream[_partitionCount];
        var probeParts = new PartitionStream[_partitionCount];
        bool createdAll = false;
        try
        {
            for (int p = 0; p < _partitionCount; p++)
            {
                TempFileOwner bo = _tempStore.RegisterFile($"ghj-build-p{p}");
                buildParts[p] = new PartitionStream(bo);
                if (!_tempStore.TryCreateFile(bo, out failure)) return false;

                TempFileOwner po = _tempStore.RegisterFile($"ghj-probe-p{p}");
                probeParts[p] = new PartitionStream(po);
                if (!_tempStore.TryCreateFile(po, out failure)) return false;
            }
            createdAll = true;
        }
        finally
        {
            if (!createdAll)
            {
                for (int p = 0; p < _partitionCount; p++)
                {
                    buildParts[p]?.Dispose(_tempStore);
                    probeParts[p]?.Dispose(_tempStore);
                }
            }
        }

        _buildPartitions = buildParts;
        _probePartitions = probeParts;
        _spilledToPartitions = true;

        // Flush all resident build entries into partitions and free resident memory + leases!
        try
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                BuildEntry e = _entries[i];
                int part = (int)(e.Hash % (ulong)_partitionCount);
                if (!_buildPartitions[part].TryAppend(_tempStore, e.Keys, e.Payload, e.OrderToken, e.ProvenanceHandle, out failure, _cancellation))
                {
                    return false;
                }
            }
        }
        finally
        {
            FreeEntryList(_entries);
            _buckets = [];
            _bucketTails = [];
            _budget.Release(ref _bucketsLease);
        }

        // Append the triggering build row
        int curPart = (int)(currentHash % (ulong)_partitionCount);
        if (!_buildPartitions[curPart].TryAppend(_tempStore, keys, payload, orderToken, provenanceHandle, out failure, _cancellation))
        {
            return false;
        }

        _tracker?.RecordContinuation(
            PlanContinuationEventKind.RunSpilled,
            _operatorId,
            oldSegmentId: $"grace-hj-resident:{_operatorId}",
            newSegmentId: $"grace-hj-partitioned:{_partitionCount}",
            cause: $"GraceHashJoinOp build state exceeded budget ({_budget.OrdinaryLimitBytes} bytes); spilled to {_partitionCount} partitions",
            acceptedSemanticFrontier: _buildRowCount,
            retainedInputReceipt: $"partitions={_partitionCount},buildRows={_buildRowCount}");
        _tracker?.RecordContinuation(
            PlanContinuationEventKind.HashStateTransferred,
            _operatorId,
            oldSegmentId: $"grace-hj-resident:{_operatorId}",
            newSegmentId: $"grace-hj-partitioned:{_partitionCount}",
            cause: $"Transferred resident hash entries to {_partitionCount} Grace-Hash partitions",
            acceptedSemanticFrontier: _buildRowCount,
            retainedInputReceipt: $"partitions={_partitionCount},buildRows={_buildRowCount}");
        return true;
    }

    private bool TryAddBuildToMergeSorter(
        ReadOnlySpan<NativeVariant> keys,
        ReadOnlySpan<NativeVariant> payload,
        long orderToken,
        uint provenanceHandle,
        bool preMatched,
        out SqlFailure? failure)
    {
        if (!_trackPreMatchedRight)
        {
            return _buildMergeSorter!.TryAdd(keys, payload, orderToken, provenanceHandle, out failure);
        }
        var extPayload = new NativeVariant[_buildPayloadCount + 1];
        payload.CopyTo(extPayload);
        extPayload[_buildPayloadCount] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = preMatched ? 1 : 0 };
        return _buildMergeSorter!.TryAdd(keys, extPayload, orderToken, provenanceHandle, out failure);
    }

    private bool TransitionToSortMergeAndAddBuild(
        ReadOnlySpan<NativeVariant> keys,
        ReadOnlySpan<NativeVariant> payload,
        long orderToken,
        uint provenanceHandle,
        out SqlFailure? failure)
    {
        if (!TransitionToSortMerge(trackPreMatchedRight: false, out failure))
        {
            return false;
        }
        return TryAddBuildToMergeSorter(keys, payload, orderToken, provenanceHandle, preMatched: false, out failure);
    }

    private bool TransitionToSortMerge(bool trackPreMatchedRight, out SqlFailure? failure)
    {
        failure = null;
        if (_tempStore is null)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.HashDomain", "Join key domain cannot be hashed and no ISqlTempStore is available for sort-merge fallback.");
            return false;
        }

        string oldSegment = _spilledToPartitions ? $"grace-hj-partitioned:{_partitionCount}" : $"grace-hj-resident:{_operatorId}";
        _usingSortMerge = true;
        _trackPreMatchedRight = trackPreMatchedRight;
        int buildSortPayloadCount = _buildPayloadCount + (trackPreMatchedRight ? 1 : 0);
        _buildMergeSorter = new ExternalMergeSort(_comparer, _keyCount, buildSortPayloadCount, _budget, _tempStore, _options, tieSign: 1, cancellation: _cancellation);
        _probeMergeSorter = new ExternalMergeSort(_comparer, _keyCount, _probePayloadCount, _budget, _tempStore, _options, tieSign: 1, cancellation: _cancellation);

        // Gate 4 B-1: if we had already spilled to Grace-Hash partitions, drain ALL spilled build & probe partitions
        // into the sort-merge sorters before disposing the partition streams so zero prior rows are lost!
        if (_spilledToPartitions)
        {
            try
            {
                if (_buildPartitions is not null)
                {
                    for (int p = 0; p < _buildPartitions.Length; p++)
                    {
                        PartitionStream bp = _buildPartitions[p];
                        if (!bp.TryReadAll(_tempStore, _keyCount, _buildPayloadCount,
                            (k, pay, tok, prov) => TryAddBuildToMergeSorter(k, pay, tok, prov, preMatched: false, out SqlFailure? af) ? null : af,
                            out failure, _cancellation))
                        {
                            return false;
                        }
                        bp.Dispose(_tempStore);
                    }
                }
                if (_probePartitions is not null)
                {
                    for (int p = 0; p < _probePartitions.Length; p++)
                    {
                        PartitionStream pp = _probePartitions[p];
                        if (!pp.TryReadAll(_tempStore, _keyCount, _probePayloadCount,
                            (k, pay, tok, prov) => _probeMergeSorter.TryAdd(k, pay, tok, prov, out SqlFailure? af) ? null : af,
                            out failure, _cancellation))
                        {
                            return false;
                        }
                        pp.Dispose(_tempStore);
                    }
                }
            }
            finally
            {
                if (_buildPartitions is not null)
                {
                    for (int p = 0; p < _buildPartitions.Length; p++)
                    {
                        if (_buildPartitions[p] is { } bp)
                        {
                            _retiredSpillWriteBytes += (long)bp.ByteLength;
                            _retiredSpillReadBytes += (long)bp.BytesRead;
                            if (bp.RecordCount > 0) _retiredSpillPartitionCount++;
                            bp.Dispose(_tempStore);
                        }
                    }
                }
                if (_probePartitions is not null)
                {
                    for (int p = 0; p < _probePartitions.Length; p++)
                    {
                        if (_probePartitions[p] is { } pp)
                        {
                            _retiredSpillWriteBytes += (long)pp.ByteLength;
                            _retiredSpillReadBytes += (long)pp.BytesRead;
                            if (pp.RecordCount > 0) _retiredSpillPartitionCount++;
                            pp.Dispose(_tempStore);
                        }
                    }
                }
                _buildPartitions = null;
                _probePartitions = null;
                _spilledToPartitions = false;
            }
        }

        // Drain resident entries (Gate 4 B-2: preserve entry.Matched in extra payload flag when trackPreMatchedRight is true).
        var drained = new List<BuildEntry>(_entries);
        _entries.Clear();
        _buckets = [];
        _bucketTails = [];
        _budget.Release(ref _bucketsLease);
        for (int i = 0; i < drained.Count; i++)
        {
            BuildEntry e = drained[i];
            _budget.Release(ref e.Lease);
            drained[i] = e;
        }

        try
        {
            for (int i = 0; i < drained.Count; i++)
            {
                BuildEntry e = drained[i];
                if (!TryAddBuildToMergeSorter(e.Keys, e.Payload, e.OrderToken, e.ProvenanceHandle, preMatched: e.Matched, out failure))
                {
                    return false;
                }
            }
        }
        finally
        {
            for (int i = 0; i < drained.Count; i++)
            {
                ClearCells(drained[i].Keys);
                ClearCells(drained[i].Payload);
            }
        }

        _tracker?.RecordContinuation(
            PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
            _operatorId,
            oldSegmentId: oldSegment,
            newSegmentId: $"sort-merge-domain-fallback:{_operatorId}",
            cause: "Unhashable key domain encountered; transferred Grace-Hash state to ExternalMergeSort sort-merge join",
            acceptedSemanticFrontier: _buildRowCount,
            retainedInputReceipt: $"buildRows={_buildRowCount},probeRows={_probeRowCount}");

        return true;
    }

    private bool EmitUnmatchedNullBuildRows(Func<GraceJoinMatch, SqlFailure?> onMatch, out SqlFailure? failure)
    {
        failure = null;
        if (_joinKind != LogicalJoinKind.Right)
        {
            return true;
        }
        if (_nullBuildPartition is not null)
        {
            return _nullBuildPartition.TryReadAll(
                _tempStore!,
                keyCount: 0,
                payloadCount: _buildPayloadCount,
                (_, payload, tok, prov) => onMatch(new GraceJoinMatch(false, [], 0, 0, true, payload, tok, prov)),
                out failure,
                _cancellation);
        }
        for (int i = 0; i < _nullBuildRows.Count; i++)
        {
            BuildEntry e = _nullBuildRows[i];
            failure = onMatch(new GraceJoinMatch(false, [], 0, 0, true, e.Payload, e.OrderToken, e.ProvenanceHandle));
            if (failure is not null) return false;
        }
        return true;
    }

    private void FreeEntryList(List<BuildEntry> list)
    {
        for (int i = 0; i < list.Count; i++)
        {
            BuildEntry e = list[i];
            _budget.Release(ref e.Lease);
            ClearCells(e.Keys);
            ClearCells(e.Payload);
        }
        list.Clear();
    }

    private static bool HasAnyNull(ReadOnlySpan<NativeVariant> keys)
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

    private static NativeVariant[] CopyArray(ReadOnlySpan<NativeVariant> src)
    {
        var arr = new NativeVariant[src.Length];
        for (int i = 0; i < src.Length; i++)
        {
            arr[i] = SelectValues.Copy(src[i]);
        }
        return arr;
    }

    private static void ClearCells(NativeVariant[]? cells)
    {
        if (cells is null) return;
        for (int i = 0; i < cells.Length; i++)
        {
            SelectValues.Clear(ref cells[i]);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        FreeEntryList(_entries);
        FreeEntryList(_nullBuildRows);
        _buckets = [];
        _bucketTails = [];
        _budget.Release(ref _bucketsLease);

        if (_tempStore is not null)
        {
            _nullBuildPartition?.Dispose(_tempStore);
            if (_buildPartitions is not null)
            {
                for (int i = 0; i < _buildPartitions.Length; i++)
                {
                    _buildPartitions[i]?.Dispose(_tempStore);
                }
            }
            if (_probePartitions is not null)
            {
                for (int i = 0; i < _probePartitions.Length; i++)
                {
                    _probePartitions[i]?.Dispose(_tempStore);
                }
            }
        }
        _nullBuildPartition = null;
        _buildPartitions = null;
        _probePartitions = null;

        _buildMergeSorter?.Dispose();
        _probeMergeSorter?.Dispose();
        _buildMergeSorter = null;
        _probeMergeSorter = null;
    }
}
