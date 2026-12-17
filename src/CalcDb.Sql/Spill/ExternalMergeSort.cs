using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using CalcDb.Expressions;
using CalcDb.Values;

namespace CalcDb.Sql.Spill;

/// <summary>One decoded record emitted by <see cref="ExternalMergeSort"/> or <see cref="SortMergeCursor"/>.</summary>
public struct SortSpillRecord : IDisposable
{
    public NativeVariant[] KeyCells { get; internal set; }
    public NativeVariant[] PayloadCells { get; internal set; }
    public long OrderToken { get; internal set; }
    public uint ProvenanceHandle { get; internal set; }

    public void Dispose()
    {
        if (KeyCells is not null)
        {
            for (int i = 0; i < KeyCells.Length; i++)
            {
                SelectValues.Clear(ref KeyCells[i]);
            }
            KeyCells = [];
        }
        if (PayloadCells is not null)
        {
            for (int i = 0; i < PayloadCells.Length; i++)
            {
                SelectValues.Clear(ref PayloadCells[i]);
            }
            PayloadCells = [];
        }
    }
}

/// <summary>
/// Bounded external stable multiway merge sort (II-11 §18, Figure F-110, T-SQL-35, T-SQL-56, T-SQL-57, T-SQL-58).
/// Preserves <c>(SQL key, tieSign * OrderToken)</c> order across arbitrary run counts and merge passes, never
/// re-evaluates expressions on spill, handles short/failed/uncertain spill I/O cleanly, computes merge fan-in
/// from real budget reservations, and keeps <c>TOP</c> cutoff equality strictly on SQL keys without tie-token breaks.
/// </summary>
public sealed class ExternalMergeSort : IDisposable
{
    private const long RunDirectoryEntryBytes = 32;
    private const long RecordOverheadBytes = 40;
    internal const long PerInputMergeBytes = 80L;
    private const long OutputMergeStagingBytes = 32L;

    private readonly SqlKeyComparer _comparer;
    private readonly SqlExecutionBudget _budget;
    private readonly ISqlTempStore? _tempStore;
    private readonly SqlExecutionOptions _options;
    private readonly TempCodecContext _codecContext;
    private readonly int _keyCount;
    private readonly int _payloadCount;
    private readonly int _tieSign;
    private readonly uint _keyDescriptorId;
    private readonly uint _schemaVersion;
    private readonly ulong _executionIncarnation;
    private readonly CancellationToken _cancellation;

    private readonly List<Entry> _resident = [];
    private readonly List<TempRunManifest> _publishedRuns = [];
    private readonly List<BudgetLease> _directoryLeases = [];
    private readonly SqlExecutionBudget.OperatorScope _operatorScope;
    private BudgetLease _cleanupLease;
    private BudgetLease _stagingLease;
    private long _maxObservedFrameBytes = PerInputMergeBytes;
    private uint _nextRunId = 1;
    private bool _finished;
    private bool _codecHandedOff;
    private bool _disposed;

    private struct Entry
    {
        public NativeVariant[] Keys;
        public NativeVariant[] Payload;
        public long OrderToken;
        public uint ProvenanceHandle;
        public BudgetLease Lease;
    }

    public ExternalMergeSort(
        SqlKeyComparer comparer,
        int keyCount,
        int payloadCount,
        SqlExecutionBudget budget,
        ISqlTempStore? tempStore,
        SqlExecutionOptions? options = null,
        int tieSign = 1,
        uint keyDescriptorId = 1,
        uint schemaVersion = 1,
        ulong executionIncarnation = 1,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(comparer);
        ArgumentNullException.ThrowIfNull(budget);
        if (keyCount < 0 || payloadCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(keyCount));
        }
        if (tieSign is not (1 or -1))
        {
            throw new ArgumentOutOfRangeException(nameof(tieSign), "tieSign must be +1 or -1.");
        }

        _comparer = comparer;
        _keyCount = keyCount;
        _payloadCount = payloadCount;
        _budget = budget;
        _tempStore = tempStore;
        _options = options ?? new SqlExecutionOptions { Budget = budget, TempStore = tempStore };
        _tieSign = tieSign;
        _keyDescriptorId = keyDescriptorId;
        _schemaVersion = schemaVersion;
        _executionIncarnation = executionIncarnation;
        _cancellation = cancellation;

        long reserveBytes = Math.Min(4096, budget.CleanupReserveBytes);
        _ = budget.TryReserve(BudgetAccount.CleanupReserve, reserveBytes, out _cleanupLease);
        _operatorScope = budget.RegisterOperator("ExternalMergeSort");
        _codecContext = new TempCodecContext(
            tempStore,
            ownerTable: null,
            chunkThresholdBytes: _options.ChunkThresholdBytes,
            maxRecordFrameBytes: _options.MaxRecordFrameBytes);
    }

    public int SpilledRunCount => _publishedRuns.Count;

    public int MergePassCount { get; private set; }

    public int ResidentCount => _resident.Count;

    internal long MaxObservedFrameBytes => _maxObservedFrameBytes;

    internal bool TryFlushResidentRun(out SqlFailure? failure) => FlushResidentRun(out failure);

    internal bool TryAreAllResidentKeysEqual(ReadOnlySpan<NativeVariant> firstKeys, out bool allEqual, out SqlFailure? failure)
    {
        allEqual = true;
        failure = null;
        for (int i = 0; i < _resident.Count; i++)
        {
            if (!_comparer.TryAreSqlKeysEqual(firstKeys, _resident[i].Keys, out bool eq, out failure))
            {
                allEqual = false;
                return false;
            }
            if (!eq)
            {
                allEqual = false;
                return true;
            }
        }
        return true;
    }

    /// <summary>
    /// Admit one already-evaluated record into the sort operator. Transfers ownership of copies of
    /// <paramref name="keyCells"/> and <paramref name="payloadCells"/>; triggers bounded run flush when needed.
    /// </summary>
    public bool TryAdd(
        ReadOnlySpan<NativeVariant> keyCells,
        ReadOnlySpan<NativeVariant> payloadCells,
        long orderToken,
        uint provenanceHandle,
        out SqlFailure? failure)
    {
        failure = null;
        if (_disposed)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.SorterDisposed", "sorter has been disposed");
            return false;
        }
        if (_finished)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.SorterAlreadyFinished", "cannot add records after Finish");
            return false;
        }
        if (_cancellation.IsCancellationRequested)
        {
            failure = SettleOnCancel();
            return false;
        }
        if (keyCells.Length != _keyCount || payloadCells.Length != _payloadCount)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.ArityMismatch", "record cell counts do not match sorter schema");
            return false;
        }

        NativeVariant[] ownedKeys = CopyCells(keyCells);
        NativeVariant[] ownedPayload = CopyCells(payloadCells);
        long entryBytes = EstimateEntryBytes(ownedKeys, ownedPayload);

        // Ensure staging lease is reserved alongside resident records if not already held.
        if (!_stagingLease.IsActive)
        {
            long stagingBytes = Math.Min(Math.Max(32L, _options.MaxRunBufferBytes / 16L), Math.Max(0L, _budget.OrdinaryLimitBytes / 8L));
            if (stagingBytes > 0 && _budget.OrdinaryRemainingBytes >= stagingBytes + (2 * RunDirectoryEntryBytes))
            {
                _ = _budget.TryReserve(BudgetAccount.TempRecords, stagingBytes, out _stagingLease);
            }
        }

        // II-11 §18: if adding this record exceeds remaining budget (leaving headroom for flush directory entry),
        // retain this incoming record in this call frame while flushing prior nonempty resident records.
        long requiredReserve = checked(entryBytes + (2 * RunDirectoryEntryBytes));
        bool needFlush = _budget.OrdinaryRemainingBytes < requiredReserve;
        BudgetLease lease = default;
        if (needFlush || !_budget.TryReserve(BudgetAccount.RowValueOwners, entryBytes, out lease))
        {
            if (_resident.Count > 0)
            {
                if (!FlushResidentRun(out failure))
                {
                    ReleaseCells(ownedKeys);
                    ReleaseCells(ownedPayload);
                    return false;
                }
                if (_budget.OrdinaryRemainingBytes < requiredReserve || !_budget.TryReserve(BudgetAccount.RowValueOwners, entryBytes, out lease))
                {
                    // Single record still exceeds ordinary budget after flushing prior run.
                    if (!TrySpillOversizedSingleRecord(ownedKeys, ownedPayload, orderToken, provenanceHandle, out failure))
                    {
                        ReleaseCells(ownedKeys);
                        ReleaseCells(ownedPayload);
                        return false;
                    }
                    return true;
                }
            }
            else if (!_budget.TryReserve(BudgetAccount.RowValueOwners, entryBytes, out lease))
            {
                if (!TrySpillOversizedSingleRecord(ownedKeys, ownedPayload, orderToken, provenanceHandle, out failure))
                {
                    ReleaseCells(ownedKeys);
                    ReleaseCells(ownedPayload);
                    return false;
                }
                return true;
            }
        }

        _resident.Add(new Entry
        {
            Keys = ownedKeys,
            Payload = ownedPayload,
            OrderToken = orderToken,
            ProvenanceHandle = provenanceHandle,
            Lease = lease,
        });
        return true;
    }

    /// <summary>
    /// Complete run generation, perform any required intermediate multi-pass merges to fit the final merge fan-in,
    /// and return a streaming <see cref="SortMergeCursor"/> (owning remaining spilled runs until disposed).
    /// </summary>
    public bool TryFinish(out SortMergeCursor? cursor, out SqlFailure? failure)
    {
        cursor = null;
        failure = null;
        if (_disposed)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.SorterDisposed", "sorter has been disposed");
            return false;
        }
        if (_finished)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.SorterAlreadyFinished", "Finish already called");
            return false;
        }
        if (_cancellation.IsCancellationRequested)
        {
            failure = SettleOnCancel();
            return false;
        }

        _finished = true;

        // If nothing spilled to disk, sort the resident entries in-memory and return an in-memory cursor.
        if (_publishedRuns.Count == 0)
        {
            if (!SortResidentInPlace(out failure))
            {
                SettleAllResources();
                return false;
            }
            _budget.Release(ref _stagingLease);
            var ownedEntries = new List<SortSpillRecord>(_resident.Count);
            foreach (Entry e in _resident)
            {
                ownedEntries.Add(new SortSpillRecord
                {
                    KeyCells = e.Keys,
                    PayloadCells = e.Payload,
                    OrderToken = e.OrderToken,
                    ProvenanceHandle = e.ProvenanceHandle,
                });
                BudgetLease l = e.Lease;
                _budget.Release(ref l);
            }
            _resident.Clear();
            cursor = new SortMergeCursor(
                _comparer,
                _tieSign,
                _keyCount,
                _payloadCount,
                _keyDescriptorId,
                _schemaVersion,
                _executionIncarnation,
                _budget,
                _tempStore,
                _codecContext,
                ownedEntries,
                [],
                []);
            _codecHandedOff = true;
            return true;
        }

        // Otherwise flush remaining nonempty resident records into the final run so all runs are cleanly ordered.
        if (_resident.Count > 0 && !FlushResidentRun(out failure))
        {
            SettleAllResources();
            return false;
        }
        _budget.Release(ref _stagingLease);

        // Compute merge fan-in from real reservations when >= 2 runs exist (1-run handoff only needs 1 RunCursor).
        if (_publishedRuns.Count > 1)
        {
            if (!ComputeMergeFanIn(needsOutputRun: false, out int fanIn, out failure))
            {
                SettleAllResources();
                return false;
            }

            // Perform multi-pass merges until the remaining runs fit within the final merge fan-in.
            while (_publishedRuns.Count > fanIn)
            {
                if (_cancellation.IsCancellationRequested)
                {
                    failure = SettleOnCancel();
                    return false;
                }
                if (!ComputeMergeFanIn(needsOutputRun: true, out int passFanIn, out failure))
                {
                    SettleAllResources();
                    return false;
                }
                int batchSize = Math.Min(passFanIn, _publishedRuns.Count);
                int startIndex = SelectSmallestContiguousBatch(batchSize);
                if (!MergeRunBatch(startIndex, batchSize, out failure))
                {
                    SettleAllResources();
                    return false;
                }
                MergePassCount++;
                if (!ComputeMergeFanIn(needsOutputRun: false, out fanIn, out failure))
                {
                    SettleAllResources();
                    return false;
                }
            }
        }

        // Hand off published runs and directory leases to SortMergeCursor for streaming final merge.
        List<TempRunManifest> handoffRuns = [.. _publishedRuns];
        List<BudgetLease> handoffDirLeases = [.. _directoryLeases];
        _publishedRuns.Clear();
        _directoryLeases.Clear();

        if (!SortMergeCursor.TryCreateFromRuns(
                _comparer,
                _tieSign,
                _keyCount,
                _payloadCount,
                _keyDescriptorId,
                _schemaVersion,
                _executionIncarnation,
                _budget,
                _tempStore!,
                _codecContext,
                handoffRuns,
                handoffDirLeases,
                _cancellation,
                out cursor,
                out failure))
        {
            foreach (TempRunManifest r in handoffRuns)
            {
                r.Retire(_tempStore);
            }
            for (int i = 0; i < handoffDirLeases.Count; i++)
            {
                BudgetLease dl = handoffDirLeases[i];
                _budget.Release(ref dl);
            }
            SettleAllResources();
            return false;
        }
        _codecHandedOff = true;
        return true;
    }

    private bool TrySpillOversizedSingleRecord(
        NativeVariant[] keys,
        NativeVariant[] payload,
        long orderToken,
        uint provenanceHandle,
        out SqlFailure? failure)
    {
        if (_tempStore is null)
        {
            failure = SqlFailure.ResourceExceeded(
                SqlPhase.Open,
                "Resource.SortBudgetExceeded",
                "sort record exceeds ordinary execution budget and no temp store is available");
            return false;
        }
        // Check if chunked encoding under a single-record run fits; if not, report resource failure cleanly.
        var tempEntry = new Entry
        {
            Keys = keys,
            Payload = payload,
            OrderToken = orderToken,
            ProvenanceHandle = provenanceHandle,
            Lease = default,
        };
        _resident.Add(tempEntry);
        if (!FlushResidentRun(out failure))
        {
            _resident.Clear();
            return false;
        }
        ReleaseCells(keys);
        ReleaseCells(payload);
        return true;
    }

    private bool FlushResidentRun(out SqlFailure? failure)
    {
        failure = null;
        if (_resident.Count == 0)
        {
            return true;
        }
        if (_tempStore is null)
        {
            failure = SqlFailure.ResourceExceeded(
                SqlPhase.Open,
                "Resource.SortBudgetExceeded",
                "sort buffer reached execution budget and no ISqlTempStore was provided");
            return false;
        }
        // Reserve staging lease BEFORE releasing resident entries? No, wait — merge after resident is freed!
        if (!SortResidentInPlace(out failure))
        {
            return false;
        }

        // Release staging lease and reserve directory entry for the run we are about to spill.
        if (!_budget.TryReserve(BudgetAccount.ResidentDirectories, RunDirectoryEntryBytes, out BudgetLease dirLease))
        {
            _budget.Release(ref _stagingLease);
            if (!_budget.TryReserve(BudgetAccount.ResidentDirectories, RunDirectoryEntryBytes, out dirLease))
            {
                if (_publishedRuns.Count >= 2
                    && ComputeMergeFanIn(needsOutputRun: true, out int earlyFanIn, out _)
                    && MergeRunBatch(0, Math.Min(earlyFanIn, _publishedRuns.Count), out failure))
                {
                    MergePassCount++;
                    if (!_budget.TryReserve(BudgetAccount.ResidentDirectories, RunDirectoryEntryBytes, out dirLease))
                    {
                        failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "Resource.RunDirectoryBudget", "run directory budget exhausted");
                        return false;
                    }
                }
                else
                {
                    failure ??= SqlFailure.ResourceExceeded(SqlPhase.Open, "Resource.RunDirectoryBudget", "run directory budget exhausted");
                    return false;
                }
            }
        }

        uint runId = _nextRunId++;
        TempFileOwner fileOwner = _tempStore.RegisterFile($"sort-run-{runId}");
        var manifest = new TempRunManifest(runId, fileOwner, TempRunKind.SortRun, _executionIncarnation, _keyDescriptorId, _schemaVersion);
        if (!_tempStore.TryCreateFile(fileOwner, out failure))
        {
            manifest.Abandon(_tempStore);
            _budget.Release(ref dirLease);
            return false;
        }

        var payloadBuffer = new List<byte>(Math.Max(256, _resident.Count * 48));
        var combined = new NativeVariant[_keyCount + _payloadCount];
        for (int i = 0; i < _resident.Count; i++)
        {
            Entry e = _resident[i];
            e.Keys.CopyTo(combined, 0);
            e.Payload.CopyTo(combined, _keyCount);
            int recStart = payloadBuffer.Count;
            if (!TempRecordCodec.TryEncode(
                    combined,
                    e.OrderToken,
                    e.ProvenanceHandle,
                    _keyDescriptorId,
                    flags: 0,
                    payloadBuffer,
                    out failure,
                    _codecContext,
                    _cancellation))
            {
                manifest.Abandon(_tempStore);
                _budget.Release(ref dirLease);
                return false;
            }
            long recBytes = payloadBuffer.Count - recStart;
            if (recBytes > _maxObservedFrameBytes)
            {
                _maxObservedFrameBytes = recBytes;
            }
        }

        byte[] payloadBytes = [.. payloadBuffer];
        ulong payloadStart = TempRunHeader.HeaderBytes;
        if (!TempStoreIo.TryWriteExact(_tempStore, fileOwner, payloadStart, payloadBytes, _cancellation, out failure))
        {
            manifest.Abandon(_tempStore);
            _budget.Release(ref dirLease);
            return false;
        }

        ulong payloadEnd = checked(payloadStart + (ulong)payloadBytes.Length);
        uint payloadCrc = TempCrc32.Compute(payloadBytes);
        var runHeader = new TempRunHeader(
            TempRunHeader.ExpectedMagic,
            TempRunHeader.ExpectedFormatVersion,
            TempRecordCodec.CodecVersion,
            TempRunKind.SortRun,
            _keyDescriptorId,
            _executionIncarnation,
            runId,
            _schemaVersion,
            (ulong)_resident.Count,
            payloadStart,
            payloadEnd,
            payloadCrc,
            0);
        byte[] hdrBytes = new byte[TempRunHeader.HeaderBytes];
        runHeader.Write(hdrBytes);
        if (!TempStoreIo.TryWriteExact(_tempStore, fileOwner, 0, hdrBytes, _cancellation, out failure))
        {
            manifest.Abandon(_tempStore);
            _budget.Release(ref dirLease);
            return false;
        }

        // finish_and_publish_run: only publish once all bytes and framing checks succeeded.
        manifest.Publish((ulong)_resident.Count, payloadStart, payloadEnd, payloadCrc);
        _publishedRuns.Add(manifest);
        _directoryLeases.Add(dirLease);

        // Retire resident entries ONLY after the readable run owns them, freeing their memory before any merge.
        for (int i = 0; i < _resident.Count; i++)
        {
            Entry e = _resident[i];
            ReleaseCells(e.Keys);
            ReleaseCells(e.Payload);
            BudgetLease l = e.Lease;
            _budget.Release(ref l);
        }
        _resident.Clear();

        // Enforce directory bound or maintain merge headroom AFTER resident memory is released.
        long transientExtra = Math.Max(0L, _maxObservedFrameBytes - PerInputMergeBytes);
        long mergeFloorBytes = OutputMergeStagingBytes + transientExtra + (2L * PerInputMergeBytes) + (2L * RunDirectoryEntryBytes);
        if (_publishedRuns.Count >= 2
            && (_publishedRuns.Count >= _options.MaxDirectoryEntries
                || _budget.OrdinaryRemainingBytes < mergeFloorBytes))
        {
            _budget.Release(ref _stagingLease);
            if (!ComputeMergeFanIn(needsOutputRun: true, out int fanIn, out failure))
            {
                return false;
            }
            int batch = Math.Min(fanIn, _publishedRuns.Count);
            int startIndex = SelectSmallestContiguousBatch(batch);
            if (!MergeRunBatch(startIndex, batch, out failure))
            {
                return false;
            }
            MergePassCount++;
        }
        return true;
    }

    private int SelectSmallestContiguousBatch(int batch)
    {
        if (batch >= _publishedRuns.Count || batch <= 0)
        {
            return 0;
        }
        ulong windowSum = 0;
        for (int i = 0; i < batch; i++)
        {
            windowSum += _publishedRuns[i].RecordCount;
        }
        int bestStart = 0;
        ulong bestSum = windowSum;
        for (int s = 1; s <= _publishedRuns.Count - batch; s++)
        {
            windowSum = windowSum - _publishedRuns[s - 1].RecordCount + _publishedRuns[s + batch - 1].RecordCount;
            if (windowSum < bestSum)
            {
                bestSum = windowSum;
                bestStart = s;
            }
        }
        return bestStart;
    }

    private bool MergeRunBatch(int startIndex, int count, out SqlFailure? failure)
    {
        failure = null;
        if (count < 2 || _tempStore is null)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.InvalidMergeBatch", $"cannot merge {count} run(s)");
            return false;
        }

        List<TempRunManifest> batchRuns = _publishedRuns.GetRange(startIndex, count);
        if (!SortMergeCursor.TryCreateFromRuns(
                _comparer,
                _tieSign,
                _keyCount,
                _payloadCount,
                _keyDescriptorId,
                _schemaVersion,
                _executionIncarnation,
                _budget,
                _tempStore,
                _codecContext,
                batchRuns,
                dirLeases: [],
                _cancellation,
                out SortMergeCursor? mergeReader,
                out failure))
        {
            return false;
        }

        uint outRunId = _nextRunId++;
        TempFileOwner outFile = _tempStore.RegisterFile($"sort-merge-{outRunId}");
        var outManifest = new TempRunManifest(outRunId, outFile, TempRunKind.SortRun, _executionIncarnation, _keyDescriptorId, _schemaVersion);
        if (!_budget.TryReserve(BudgetAccount.ResidentDirectories, RunDirectoryEntryBytes, out BudgetLease outDirLease))
        {
            mergeReader!.DetachRunsWithoutRetiring();
            mergeReader.Dispose();
            outManifest.Abandon(_tempStore);
            failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "Resource.RunDirectoryBudget", "peak old+new run directory budget exhausted during merge");
            return false;
        }
        if (!_budget.TryReserve(BudgetAccount.TempRecords, OutputMergeStagingBytes, out BudgetLease outStageLease))
        {
            mergeReader!.DetachRunsWithoutRetiring();
            mergeReader.Dispose();
            outManifest.Abandon(_tempStore);
            _budget.Release(ref outDirLease);
            failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "Resource.MergeStagingBudget", "merge output staging budget exhausted");
            return false;
        }
        if (!_tempStore.TryCreateFile(outFile, out failure))
        {
            mergeReader!.DetachRunsWithoutRetiring();
            mergeReader.Dispose();
            outManifest.Abandon(_tempStore);
            _budget.Release(ref outStageLease);
            _budget.Release(ref outDirLease);
            return false;
        }

        var payloadBuffer = new List<byte>(1024);
        var combined = new NativeVariant[_keyCount + _payloadCount];
        ulong writtenCount = 0;
        try
        {
            while (mergeReader!.TryNext(out SortSpillRecord rec, out failure))
            {
                using (rec)
                {
                    rec.KeyCells.CopyTo(combined, 0);
                    rec.PayloadCells.CopyTo(combined, _keyCount);
                    int recStart = payloadBuffer.Count;
                    if (!TempRecordCodec.TryEncode(
                            combined,
                            rec.OrderToken,
                            rec.ProvenanceHandle,
                            _keyDescriptorId,
                            flags: 0,
                            payloadBuffer,
                            out failure,
                            _codecContext,
                            _cancellation))
                    {
                        outManifest.Abandon(_tempStore);
                        _budget.Release(ref outStageLease);
                        _budget.Release(ref outDirLease);
                        mergeReader.DetachRunsWithoutRetiring();
                        return false;
                    }
                    long recBytes = payloadBuffer.Count - recStart;
                    if (recBytes > _maxObservedFrameBytes)
                    {
                        _maxObservedFrameBytes = recBytes;
                    }
                    writtenCount++;
                }
            }
            if (failure is not null)
            {
                outManifest.Abandon(_tempStore);
                _budget.Release(ref outStageLease);
                _budget.Release(ref outDirLease);
                mergeReader.DetachRunsWithoutRetiring();
                return false;
            }
            // Detach before Dispose so input runs are retired ONLY AFTER outManifest publishes.
            mergeReader.DetachRunsWithoutRetiring();
        }
        finally
        {
            mergeReader?.Dispose();
        }

        byte[] payloadBytes = [.. payloadBuffer];
        ulong payloadStart = TempRunHeader.HeaderBytes;
        if (!TempStoreIo.TryWriteExact(_tempStore, outFile, payloadStart, payloadBytes, _cancellation, out failure))
        {
            outManifest.Abandon(_tempStore);
            _budget.Release(ref outStageLease);
            _budget.Release(ref outDirLease);
            return false;
        }
        ulong payloadEnd = checked(payloadStart + (ulong)payloadBytes.Length);
        uint payloadCrc = TempCrc32.Compute(payloadBytes);
        var hdr = new TempRunHeader(
            TempRunHeader.ExpectedMagic,
            TempRunHeader.ExpectedFormatVersion,
            TempRecordCodec.CodecVersion,
            TempRunKind.SortRun,
            _keyDescriptorId,
            _executionIncarnation,
            outRunId,
            _schemaVersion,
            writtenCount,
            payloadStart,
            payloadEnd,
            payloadCrc,
            0);
        byte[] hdrBytes = new byte[TempRunHeader.HeaderBytes];
        hdr.Write(hdrBytes);
        if (!TempStoreIo.TryWriteExact(_tempStore, outFile, 0, hdrBytes, _cancellation, out failure))
        {
            outManifest.Abandon(_tempStore);
            _budget.Release(ref outStageLease);
            _budget.Release(ref outDirLease);
            return false;
        }
        _budget.Release(ref outStageLease);

        // Publish replacement output run BEFORE retiring predecessor input runs (T-SQL-57 / II-11 §18).
        outManifest.Publish(writtenCount, payloadStart, payloadEnd, payloadCrc);

        for (int i = 0; i < count; i++)
        {
            batchRuns[i].Retire(_tempStore);
            BudgetLease oldLease = _directoryLeases[startIndex + i];
            _budget.Release(ref oldLease);
        }
        _publishedRuns.RemoveRange(startIndex, count);
        _directoryLeases.RemoveRange(startIndex, count);
        _publishedRuns.Insert(startIndex, outManifest);
        _directoryLeases.Insert(startIndex, outDirLease);
        return true;
    }

    private bool ComputeMergeFanIn(bool needsOutputRun, out int fanIn, out SqlFailure? failure)
    {
        failure = null;
        // Real per-input reservation: base header buffer per open RunCursor plus transient growth for one active frame.
        long transientExtra = Math.Max(0L, _maxObservedFrameBytes - PerInputMergeBytes);
        long fixedOverhead = OutputMergeStagingBytes + (needsOutputRun ? RunDirectoryEntryBytes : 0L) + transientExtra;

        long available = _budget.OrdinaryRemainingBytes;
        if (available < fixedOverhead + (2L * PerInputMergeBytes))
        {
            // When transient frame headroom exceeds a tiny stress budget, still check whether base 2-way merge fits;
            // RunCursor.TryAdvance enforces the exact per-frame TryResize against SqlExecutionBudget.
            long baseOverhead = OutputMergeStagingBytes + (needsOutputRun ? RunDirectoryEntryBytes : 0L);
            if (available < baseOverhead + (2L * PerInputMergeBytes))
            {
                fanIn = 0;
                failure = SqlFailure.ResourceExceeded(
                    SqlPhase.Open,
                    "Resource.TwoWayMergeCannotFit",
                    $"2-way merge cannot fit in remaining execution budget ({available} bytes remaining, requires {baseOverhead + (2L * PerInputMergeBytes)})");
                return false;
            }
            fanIn = 2;
            return true;
        }

        long maxByBudget = (available - fixedOverhead) / PerInputMergeBytes;
        fanIn = (int)Math.Clamp(maxByBudget, 2, Math.Max(2, _options.MaxMergeFanIn));
        return true;
    }

    private bool SortResidentInPlace(out SqlFailure? failure)
    {
        failure = null;
        if (_resident.Count <= 1)
        {
            return true;
        }

        SqlFailure? compareFailure = null;
        int[] order = new int[_resident.Count];
        for (int i = 0; i < order.Length; i++)
        {
            order[i] = i;
        }
        Array.Sort(order, (x, y) =>
        {
            if (compareFailure is not null)
            {
                return 0;
            }
            Entry a = _resident[x];
            Entry b = _resident[y];
            if (!_comparer.TryCompare(a.Keys, b.Keys, out int cmp, out SqlFailure? f))
            {
                compareFailure = f;
                return 0;
            }
            return cmp != 0 ? cmp : _tieSign * a.OrderToken.CompareTo(b.OrderToken);
        });
        if (compareFailure is not null)
        {
            failure = compareFailure;
            return false;
        }
        var sorted = new List<Entry>(_resident.Count);
        foreach (int idx in order)
        {
            sorted.Add(_resident[idx]);
        }
        _resident.Clear();
        _resident.AddRange(sorted);
        return true;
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
        for (int i = 0; i < _resident.Count; i++)
        {
            Entry e = _resident[i];
            ReleaseCells(e.Keys);
            ReleaseCells(e.Payload);
            BudgetLease l = e.Lease;
            _budget.Release(ref l);
        }
        _resident.Clear();

        foreach (TempRunManifest run in _publishedRuns)
        {
            run.Abandon(_tempStore);
        }
        _publishedRuns.Clear();

        for (int i = 0; i < _directoryLeases.Count; i++)
        {
            BudgetLease l = _directoryLeases[i];
            _budget.Release(ref l);
        }
        _directoryLeases.Clear();

        if (!_codecHandedOff)
        {
            _codecContext.ReleaseChunkFiles();
        }
        _budget.Release(ref _stagingLease);
        _budget.Release(ref _cleanupLease);
        _operatorScope.Dispose();
    }

    private static NativeVariant[] CopyCells(ReadOnlySpan<NativeVariant> src)
    {
        if (src.Length == 0)
        {
            return [];
        }
        var copy = new NativeVariant[src.Length];
        for (int i = 0; i < src.Length; i++)
        {
            copy[i] = SelectValues.Copy(src[i]);
        }
        return copy;
    }

    private static void ReleaseCells(NativeVariant[] cells)
    {
        for (int i = 0; i < cells.Length; i++)
        {
            SelectValues.Clear(ref cells[i]);
        }
    }

    private static long EstimateEntryBytes(ReadOnlySpan<NativeVariant> keys, ReadOnlySpan<NativeVariant> payload) =>
        checked(RecordOverheadBytes + TempRecordCodec.EstimateOwnedBytes(keys) + TempRecordCodec.EstimateOwnedBytes(payload));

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
}

/// <summary>
/// Streaming multiway merge cursor over in-memory sorted records or published <see cref="TempRunManifest"/> streams
/// (II-11 §18, Figure F-110, T-SQL-35, T-SQL-56).
/// </summary>
public sealed class SortMergeCursor : IDisposable
{
    private readonly SqlKeyComparer _comparer;
    private readonly int _tieSign;
    private readonly int _keyCount;
    private readonly int _payloadCount;
    private readonly SqlExecutionBudget _budget;
    private readonly ISqlTempStore? _tempStore;
    private readonly TempCodecContext? _codecContext;
    private readonly List<SortSpillRecord>? _inMemory;
    private readonly List<TempRunManifest> _runs;
    private readonly List<BudgetLease> _dirLeases;
    private readonly RunCursor[] _runCursors;
    private readonly List<int> _heap = [];
    private int _inMemoryPos;
    private bool _retireRunsOnDispose = true;
    private bool _disposed;

    internal SortMergeCursor(
        SqlKeyComparer comparer,
        int tieSign,
        int keyCount,
        int payloadCount,
        uint keyDescriptorId,
        uint schemaVersion,
        ulong executionIncarnation,
        SqlExecutionBudget budget,
        ISqlTempStore? tempStore,
        TempCodecContext codecContext,
        List<SortSpillRecord>? inMemory,
        List<TempRunManifest> runs,
        List<BudgetLease> dirLeases,
        RunCursor[]? initializedCursors = null)
    {
        _comparer = comparer;
        _tieSign = tieSign;
        _keyCount = keyCount;
        _payloadCount = payloadCount;
        _budget = budget;
        _tempStore = tempStore;
        _codecContext = codecContext;
        _inMemory = inMemory;
        _runs = [.. runs];
        _dirLeases = [.. dirLeases];
        _runCursors = initializedCursors ?? [];
        for (int i = 0; i < _runCursors.Length; i++)
        {
            if (_runCursors[i].HasCurrent)
            {
                _heap.Add(i);
            }
        }
        if (_heap.Count > 1 && !BuildHeap(out _))
        {
            // Callers via TryCreateFromRuns pre-validate heap construction.
        }
    }

    internal static bool TryCreateFromRuns(
        SqlKeyComparer comparer,
        int tieSign,
        int keyCount,
        int payloadCount,
        uint keyDescriptorId,
        uint schemaVersion,
        ulong executionIncarnation,
        SqlExecutionBudget budget,
        ISqlTempStore tempStore,
        TempCodecContext codecContext,
        List<TempRunManifest> runs,
        List<BudgetLease> dirLeases,
        CancellationToken cancellation,
        out SortMergeCursor? cursor,
        out SqlFailure? failure)
    {
        cursor = null;
        failure = null;
        var runCursors = new RunCursor[runs.Count];
        int created = 0;
        try
        {
            for (int i = 0; i < runs.Count; i++)
            {
                if (!RunCursor.TryOpen(
                        runs[i],
                        tempStore,
                        codecContext,
                        keyCount,
                        payloadCount,
                        keyDescriptorId,
                        schemaVersion,
                        executionIncarnation,
                        budget,
                        cancellation,
                        out RunCursor? rc,
                        out failure))
                {
                    for (int j = 0; j < created; j++)
                    {
                        runCursors[j].Dispose();
                    }
                    return false;
                }
                runCursors[created++] = rc!;
            }

            var result = new SortMergeCursor(
                comparer,
                tieSign,
                keyCount,
                payloadCount,
                keyDescriptorId,
                schemaVersion,
                executionIncarnation,
                budget,
                tempStore,
                codecContext,
                inMemory: null,
                runs,
                dirLeases,
                runCursors);
            if (!result.BuildHeap(out failure))
            {
                result.DetachRunsWithoutRetiring();
                result.Dispose();
                return false;
            }
            cursor = result;
            return true;
        }
        catch (Exception ex)
        {
            for (int j = 0; j < created; j++)
            {
                runCursors[j].Dispose();
            }
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.MergeOpenFailed", ex.Message);
            return false;
        }
    }

    internal void DetachRunsWithoutRetiring()
    {
        _retireRunsOnDispose = false;
    }

    public bool TryNext(out SortSpillRecord record, out SqlFailure? failure)
    {
        record = default;
        failure = null;
        if (_disposed)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.CursorDisposed", "merge cursor is disposed");
            return false;
        }
        if (_inMemory is not null)
        {
            if (_inMemoryPos >= _inMemory.Count)
            {
                return false;
            }
            record = _inMemory[_inMemoryPos];
            _inMemory[_inMemoryPos] = default;
            _inMemoryPos++;
            return true;
        }
        if (_heap.Count == 0)
        {
            return false;
        }

        int topIdx = _heap[0];
        RunCursor winner = _runCursors[topIdx];
        record = winner.TakeCurrent();

        if (!winner.TryAdvance(out failure))
        {
            if (failure is not null)
            {
                record.Dispose();
                return false;
            }
            // Run exhausted: replace root with last heap element and sift down while returning the winning record.
            int last = _heap[^1];
            _heap.RemoveAt(_heap.Count - 1);
            if (_heap.Count > 0)
            {
                _heap[0] = last;
                if (!SiftDown(0, out failure))
                {
                    record.Dispose();
                    return false;
                }
            }
            return true;
        }

        if (!SiftDown(0, out failure))
        {
            record.Dispose();
            return false;
        }
        return true;
    }

    /// <summary>
    /// Drain up to <paramref name="topCount"/> records plus all trailing records whose SQL keys tie the cutoff
    /// record's SQL keys, never breaking cutoff equality on internal <c>OrderToken</c>s (T-SQL-35, F-110).
    /// </summary>
    public bool TryDrainTopWithTies(long topCount, out List<SortSpillRecord> records, out SqlFailure? failure)
    {
        records = [];
        failure = null;
        if (topCount <= 0)
        {
            return true;
        }

        NativeVariant[]? cutoffKeys = null;
        try
        {
            while (TryNext(out SortSpillRecord rec, out failure))
            {
                if (records.Count < topCount)
                {
                    records.Add(rec);
                    if (records.Count == topCount)
                    {
                        cutoffKeys = new NativeVariant[_keyCount];
                        for (int k = 0; k < _keyCount; k++)
                        {
                            cutoffKeys[k] = SelectValues.Copy(rec.KeyCells[k]);
                        }
                    }
                    continue;
                }

                // Cutoff reached: keep record ONLY if SQL keys equal cutoffKeys (ignoring OrderToken).
                if (!_comparer.TryAreSqlKeysEqual(cutoffKeys!, rec.KeyCells, out bool tied, out failure))
                {
                    rec.Dispose();
                    DisposeList(records);
                    return false;
                }
                if (!tied)
                {
                    rec.Dispose();
                    break;
                }
                records.Add(rec);
            }
            if (failure is not null)
            {
                DisposeList(records);
                return false;
            }
            return true;
        }
        finally
        {
            if (cutoffKeys is not null)
            {
                for (int k = 0; k < cutoffKeys.Length; k++)
                {
                    SelectValues.Clear(ref cutoffKeys[k]);
                }
            }
        }
    }

    private static void DisposeList(List<SortSpillRecord> records)
    {
        for (int i = 0; i < records.Count; i++)
        {
            SortSpillRecord r = records[i];
            r.Dispose();
        }
        records.Clear();
    }

    private bool BuildHeap(out SqlFailure? failure)
    {
        failure = null;
        for (int i = (_heap.Count / 2) - 1; i >= 0; i--)
        {
            if (!SiftDown(i, out failure))
            {
                return false;
            }
        }
        return true;
    }

    private bool SiftDown(int index, out SqlFailure? failure)
    {
        failure = null;
        int n = _heap.Count;
        while (true)
        {
            int left = (2 * index) + 1;
            if (left >= n)
            {
                break;
            }
            int smallest = left;
            int right = left + 1;
            if (right < n)
            {
                if (!TryCompareCursors(_heap[right], _heap[left], out int rc, out failure))
                {
                    return false;
                }
                if (rc < 0)
                {
                    smallest = right;
                }
            }
            if (!TryCompareCursors(_heap[smallest], _heap[index], out int sc, out failure))
            {
                return false;
            }
            if (sc >= 0)
            {
                break;
            }
            (_heap[index], _heap[smallest]) = (_heap[smallest], _heap[index]);
            index = smallest;
        }
        return true;
    }

    private bool TryCompareCursors(int idxA, int idxB, out int cmp, out SqlFailure? failure)
    {
        ref readonly SortSpillRecord a = ref _runCursors[idxA].Current;
        ref readonly SortSpillRecord b = ref _runCursors[idxB].Current;
        if (!_comparer.TryCompare(a.KeyCells, b.KeyCells, out cmp, out failure))
        {
            return false;
        }
        if (cmp == 0)
        {
            cmp = _tieSign * a.OrderToken.CompareTo(b.OrderToken);
        }
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_inMemory is not null)
        {
            for (int i = _inMemoryPos; i < _inMemory.Count; i++)
            {
                SortSpillRecord r = _inMemory[i];
                r.Dispose();
            }
            _inMemory.Clear();
        }
        foreach (RunCursor rc in _runCursors)
        {
            rc?.Dispose();
        }
        if (_retireRunsOnDispose)
        {
            foreach (TempRunManifest run in _runs)
            {
                run.Retire(_tempStore);
            }
            _runs.Clear();
            _codecContext?.ReleaseChunkFiles();
        }
        for (int i = 0; i < _dirLeases.Count; i++)
        {
            BudgetLease dl = _dirLeases[i];
            _budget.Release(ref dl);
        }
        _dirLeases.Clear();
        GC.SuppressFinalize(this);
    }

    internal sealed class RunCursor : IDisposable
    {
        private readonly TempRunManifest _manifest;
        private readonly ISqlTempStore _store;
        private readonly TempCodecContext _codecContext;
        private readonly int _keyCount;
        private readonly int _payloadCount;
        private readonly uint _keyDescriptorId;
        private readonly SqlExecutionBudget _budget;
        private readonly CancellationToken _cancellation;
        private readonly ulong _payloadStart;
        private readonly ulong _payloadEnd;
        private readonly uint _expectedPayloadCrc;
        private ulong _fileOffset;
        private ulong _recordsRead;
        private uint _runningCrc;
        private byte[] _frameBuffer;
        private BudgetLease _bufferLease;
        private SortSpillRecord _current;
        private bool _hasCurrent;
        private bool _disposed;

        private RunCursor(
            TempRunManifest manifest,
            ISqlTempStore store,
            TempCodecContext codecContext,
            int keyCount,
            int payloadCount,
            uint keyDescriptorId,
            SqlExecutionBudget budget,
            ulong payloadStart,
            ulong payloadEnd,
            uint expectedPayloadCrc,
            BudgetLease bufferLease,
            CancellationToken cancellation)
        {
            _manifest = manifest;
            _store = store;
            _codecContext = codecContext;
            _keyCount = keyCount;
            _payloadCount = payloadCount;
            _keyDescriptorId = keyDescriptorId;
            _budget = budget;
            _cancellation = cancellation;
            _payloadStart = payloadStart;
            _payloadEnd = payloadEnd;
            _expectedPayloadCrc = expectedPayloadCrc;
            _fileOffset = payloadStart;
            _frameBuffer = new byte[Math.Max((int)ExternalMergeSort.PerInputMergeBytes, TempRecordCodec.HeaderBytes)];
            _bufferLease = bufferLease;
        }

        public bool HasCurrent => _hasCurrent;

        public ref readonly SortSpillRecord Current => ref _current;

        public static bool TryOpen(
            TempRunManifest manifest,
            ISqlTempStore store,
            TempCodecContext codecContext,
            int keyCount,
            int payloadCount,
            uint keyDescriptorId,
            uint schemaVersion,
            ulong executionIncarnation,
            SqlExecutionBudget budget,
            CancellationToken cancellation,
            out RunCursor? cursor,
            out SqlFailure? failure)
        {
            cursor = null;
            failure = null;
            if (manifest.State != TempRunState.Published)
            {
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.UnpublishedRun", $"cannot read run {manifest.RunId} in state {manifest.State}");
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
                    schemaVersion,
                    TempRunKind.SortRun,
                    out TempRunHeader header,
                    out failure))
            {
                return false;
            }

            if (!budget.TryReserve(BudgetAccount.TempRecords, ExternalMergeSort.PerInputMergeBytes, out BudgetLease bufLease))
            {
                failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "Resource.SortMergeBufferBudget", "insufficient budget for sort run reader buffer");
                return false;
            }
            var rc = new RunCursor(
                manifest,
                store,
                codecContext,
                keyCount,
                payloadCount,
                keyDescriptorId,
                budget,
                header.PayloadStartOffset,
                header.ValidPayloadEndOffset,
                header.PayloadCrc32,
                bufLease,
                cancellation);
            if (!rc.TryAdvance(out failure) && failure is not null)
            {
                rc.Dispose();
                return false;
            }
            cursor = rc;
            return true;
        }

        public SortSpillRecord TakeCurrent()
        {
            SortSpillRecord r = _current;
            _current = default;
            _hasCurrent = false;
            return r;
        }

        public bool TryAdvance(out SqlFailure? failure)
        {
            failure = null;
            if (_hasCurrent)
            {
                _current.Dispose();
                _hasCurrent = false;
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
                        "TempWork.RecordCountMismatch",
                        $"run {_manifest.RunId} ended after {_recordsRead} records, expected {_manifest.RecordCount}");
                    return false;
                }
                if (_runningCrc != _expectedPayloadCrc)
                {
                    failure = SqlFailure.TempWork(
                        SqlPhase.Open,
                        "TempWork.CorruptRunPayload",
                        $"run {_manifest.RunId} payload CRC mismatch (expected 0x{_expectedPayloadCrc:X8}, got 0x{_runningCrc:X8})");
                    return false;
                }
                return false;
            }

            ulong remaining = _payloadEnd - _fileOffset;
            if (remaining < TempRecordCodec.HeaderBytes)
            {
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.TruncatedRecordHeader", $"trailing {remaining} bytes in run {_manifest.RunId}");
                return false;
            }

            if (!TempStoreIo.TryReadExact(
                    _store,
                    _manifest.FileOwner,
                    _fileOffset,
                    _frameBuffer.AsMemory(0, TempRecordCodec.HeaderBytes),
                    _cancellation,
                    out failure))
            {
                return false;
            }

            uint totalLength = BinaryPrimitives.ReadUInt32LittleEndian(_frameBuffer.AsSpan(0, 4));
            if (totalLength < TempRecordCodec.HeaderBytes
                || totalLength > (uint)_codecContext.MaxRecordFrameBytes
                || totalLength > remaining)
            {
                failure = SqlFailure.TempWork(
                    SqlPhase.Open,
                    "TempWork.InvalidRecordLength",
                    $"record length {totalLength} invalid for remaining {remaining} bytes in run {_manifest.RunId}");
                return false;
            }

            byte[] readBuf = _frameBuffer;
            bool grewLease = false;
            if ((int)totalLength > _frameBuffer.Length)
            {
                if (!_budget.TryResize(ref _bufferLease, (long)totalLength))
                {
                    failure = SqlFailure.ResourceExceeded(
                        SqlPhase.Open,
                        "Resource.SortMergeFrameBudget",
                        $"sort merge frame buffer ({totalLength} bytes) exceeds ordinary execution budget");
                    return false;
                }
                grewLease = true;
            }

            try
            {
                if (grewLease)
                {
                    readBuf = new byte[(int)totalLength];
                    _frameBuffer.AsSpan(0, TempRecordCodec.HeaderBytes).CopyTo(readBuf);
                }
                int bodyBytes = (int)totalLength - TempRecordCodec.HeaderBytes;
                if (bodyBytes > 0 && !TempStoreIo.TryReadExact(
                        _store,
                        _manifest.FileOwner,
                        checked(_fileOffset + TempRecordCodec.HeaderBytes),
                        readBuf.AsMemory(TempRecordCodec.HeaderBytes, bodyBytes),
                        _cancellation,
                        out failure))
                {
                    return false;
                }

                ReadOnlySpan<byte> frame = readBuf.AsSpan(0, (int)totalLength);
                _runningCrc = TempCrc32.Update(_runningCrc, frame);

                if (!TempRecordCodec.TryDecode(
                        frame,
                        out TempRecordHeader recHdr,
                        out NativeVariant[] allCells,
                        out int consumed,
                        out failure,
                        expectedKeyDescriptorId: _keyDescriptorId,
                        expectedCellCount: _keyCount + _payloadCount,
                        context: _codecContext))
                {
                    return false;
                }
                if (consumed != (int)totalLength)
                {
                    // I-02 / II-11 §18 (BUG-CRB-015): release decoded owned cells before failing on frame mismatch.
                    for (int i = 0; i < allCells.Length; i++)
                    {
                        SelectValues.Clear(ref allCells[i]);
                    }
                    failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.FrameLengthMismatch", $"decoded {consumed} bytes, expected {totalLength}");
                    return false;
                }

                _fileOffset = checked(_fileOffset + totalLength);
                _recordsRead++;
                var keys = new NativeVariant[_keyCount];
                var payload = new NativeVariant[_payloadCount];
                Array.Copy(allCells, 0, keys, 0, _keyCount);
                Array.Copy(allCells, _keyCount, payload, 0, _payloadCount);
                _current = new SortSpillRecord
                {
                    KeyCells = keys,
                    PayloadCells = payload,
                    OrderToken = recHdr.OrderToken,
                    ProvenanceHandle = recHdr.ProvenanceHandle,
                };
                _hasCurrent = true;
                return true;
            }
            finally
            {
                if (grewLease)
                {
                    _ = _budget.TryResize(ref _bufferLease, _frameBuffer.Length);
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
            if (_hasCurrent)
            {
                _current.Dispose();
                _hasCurrent = false;
            }
            _budget.Release(ref _bufferLease);
        }
    }
}
