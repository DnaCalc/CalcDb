using System.Diagnostics.CodeAnalysis;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Foundation;

namespace CalcDb.Sql.Spill;

/// <summary>
/// Bounded hash table with deterministic hash-seed injection, full qualified equality residual checks,
/// peak old+new directory rehash reservation, bag/unique modes, and an installed hash-to-spill continuation
/// into <see cref="ExternalMergeSort"/> that handles skew without unbounded repartitioning (II-11 §20, T-SQL-31, T-SQL-32, T-SQL-60).
/// </summary>
public sealed class SpillableHashTable : IDisposable
{
    private const long BucketSlotBytes = 4;
    private const long EntryArenaStrideBytes = 72;

    private readonly SqlKeyComparer _comparer;
    private readonly TextCollation? _collation;
    private readonly IReadOnlyList<SqlKeyColumnSpec>? _keySpecs;
    private readonly int _keyCount;
    private readonly int _payloadCount;
    private readonly bool _allowDuplicates;
    private readonly ulong _hashSeed;
    private readonly SqlExecutionBudget _budget;
    private readonly ISqlTempStore? _tempStore;
    private readonly SqlExecutionOptions _options;
    private readonly uint _keyDescriptorId;
    private readonly uint _schemaVersion;
    private readonly ulong _executionIncarnation;
    private readonly Func<NativeVariant[], NativeVariant[], SqlFailure?>? _duplicateValidator;
    private readonly CancellationToken _cancellation;

    private readonly SqlExecutionBudget.OperatorScope _operatorScope;
    private BudgetLease _cleanupLease;
    private BudgetLease _bucketDirLease;
    private BudgetLease _entryArenaLease;

    private int[] _buckets;
    private HashEntry[] _entries;
    private BudgetLease[] _entryPayloadLeases;
    private int _count;
    private int _resizeThreshold;
    private long _insertionSequence;
    private bool _spilledToContinuation;
    private bool _residentFrozen;
    private ExternalMergeSort? _spillSorter;
    private bool _finished;
    private bool _disposed;

    internal struct HashEntry
    {
        public ulong Hash;
        public int NextInBucket;
        public NativeVariant[] Keys;
        public NativeVariant[] Payload;
        public long OrderToken;
        public long InsertionSequence;
        public uint ProvenanceHandle;
    }

    public SpillableHashTable(
        SqlKeyComparer comparer,
        int keyCount,
        int payloadCount,
        SqlExecutionBudget budget,
        ISqlTempStore? tempStore,
        bool allowDuplicates = false,
        SqlExecutionOptions? options = null,
        IReadOnlyList<SqlKeyColumnSpec>? keySpecs = null,
        Func<NativeVariant[], NativeVariant[], SqlFailure?>? duplicateValidator = null,
        uint keyDescriptorId = 1,
        uint schemaVersion = 1,
        ulong executionIncarnation = 1,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(comparer);
        ArgumentNullException.ThrowIfNull(budget);
        if (keyCount <= 0 || payloadCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(keyCount));
        }

        _comparer = comparer;
        _collation = comparer.Collation;
        _keySpecs = keySpecs ?? comparer.Columns;
        _keyCount = keyCount;
        _payloadCount = payloadCount;
        _allowDuplicates = allowDuplicates;
        _budget = budget;
        _tempStore = tempStore;
        _options = options ?? new SqlExecutionOptions { Budget = budget, TempStore = tempStore };
        _hashSeed = _options.HashSeed;
        _duplicateValidator = duplicateValidator;
        _keyDescriptorId = keyDescriptorId;
        _schemaVersion = schemaVersion;
        _executionIncarnation = executionIncarnation;
        _cancellation = cancellation;

        long reserveBytes = Math.Min(4096, budget.CleanupReserveBytes);
        _ = budget.TryReserve(BudgetAccount.CleanupReserve, reserveBytes, out _cleanupLease);
        _operatorScope = budget.RegisterOperator(allowDuplicates ? "SpillableHashTable" : "SpillableHashDistinct");

        int initialCap = 16;
        if (!budget.TryReserve(BudgetAccount.ResidentDirectories, initialCap * BucketSlotBytes, out _bucketDirLease)
            || !budget.TryReserve(BudgetAccount.ResidentDirectories, initialCap * EntryArenaStrideBytes, out _entryArenaLease))
        {
            budget.Release(ref _bucketDirLease);
            budget.Release(ref _entryArenaLease);
            _buckets = [];
            _entries = [];
            _entryPayloadLeases = [];
            _spilledToContinuation = true;
        }
        else
        {
            _buckets = new int[initialCap];
            Array.Fill(_buckets, -1);
            _entries = new HashEntry[initialCap];
            _entryPayloadLeases = new BudgetLease[initialCap];
            _resizeThreshold = (initialCap * 3) / 4;
        }
    }

    public ulong HashSeed => _hashSeed;

    public bool SpilledToContinuation => _spilledToContinuation;

    public int ResidentEntryCount => _count;

    public long HashCollisionCount { get; private set; }

    public int RehashCount { get; private set; }

    private int _finalSpilledRunCount;
    private long _finalTotalSpillWriteBytes;

    public int SpilledRunCount => _spillSorter is not null ? _spillSorter.SpilledRunCount : _finalSpilledRunCount;

    public long TotalSpillWriteBytes => _spillSorter is not null ? _spillSorter.TotalSpillWriteBytes : _finalTotalSpillWriteBytes;

    /// <summary>
    /// Admit one record into the hash table. When unique mode is selected, collapses SQL-equal duplicates via
    /// full qualified equality checks; when bag mode is selected, retains all duplicate occurrences. Transitions
    /// via the installed hash-to-spill continuation if budget fills or the domain cannot be hashed congruently.
    /// </summary>
    public bool TryInsert(
        ReadOnlySpan<NativeVariant> keyCells,
        ReadOnlySpan<NativeVariant> payloadCells,
        long orderToken,
        uint provenanceHandle,
        out bool inserted,
        out SqlFailure? failure)
    {
        inserted = false;
        failure = null;
        if (_disposed)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.HashDisposed", "hash table is disposed");
            return false;
        }
        if (_finished)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.HashFinished", "cannot insert after Finish");
            return false;
        }
        if (_cancellation.IsCancellationRequested)
        {
            failure = SettleOnCancel();
            return false;
        }
        if (keyCells.Length != _keyCount || payloadCells.Length != _payloadCount)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.ArityMismatch", "hash table cell counts mismatch");
            return false;
        }

        long insertionSeq = _insertionSequence++;

        if (_spilledToContinuation)
        {
            if (_residentFrozen && !_allowDuplicates && _buckets.Length > 0)
            {
                if (RelationalHash.TryHashTuple(keyCells, _collation, _hashSeed, out ulong frozenHash, _keySpecs))
                {
                    int frozenBucket = (int)(frozenHash & (ulong)(_buckets.Length - 1));
                    if (!TryProbeUniqueBucket(frozenBucket, frozenHash, keyCells, out bool foundDuplicate, out failure))
                    {
                        return false;
                    }
                    if (foundDuplicate)
                    {
                        inserted = false;
                        return true;
                    }
                }
                else
                {
                    // Unhashable key cannot probe the frozen hash directory; flush resident entries into the sorter.
                    if (!FlushFrozenResidentToSorter(out failure))
                    {
                        return false;
                    }
                }
            }
            bool unhashableFallback = _spillSorter is null
                && _tempStore is null
                && !RelationalHash.TryHashTuple(keyCells, _collation, _hashSeed, out _, _keySpecs);
            return TryInsertIntoContinuation(
                keyCells,
                payloadCells,
                orderToken,
                insertionSeq,
                provenanceHandle,
                out inserted,
                out failure,
                allowInMemorySorter: unhashableFallback);
        }

        if (!RelationalHash.TryHashTuple(keyCells, _collation, _hashSeed, out ulong hash, _keySpecs))
        {
            // BUG-REV-049 (I-11, II-11 §§20-21, T-SQL-31, T-SQL-60): an unhashable key (e.g. non-General
            // collation text or null-pointer VT_ARRAY|VT_UI1) transitions to ExternalMergeSort even when
            // _tempStore is null so bounded-resident execution still succeeds while entries fit in _budget.
            if (!TransitionToSpillContinuation(freezeResident: false, out failure, allowInMemorySorter: true))
            {
                return false;
            }
            return TryInsertIntoContinuation(
                keyCells,
                payloadCells,
                orderToken,
                insertionSeq,
                provenanceHandle,
                out inserted,
                out failure,
                allowInMemorySorter: true);
        }

        int bucketIdx = (int)(hash & (ulong)(_buckets.Length - 1));
        if (!_allowDuplicates)
        {
            if (!TryProbeUniqueBucket(bucketIdx, hash, keyCells, out bool foundDuplicate, out failure))
            {
                return false;
            }
            if (foundDuplicate)
            {
                inserted = false;
                return true;
            }
        }
        else
        {
            // Bag mode: still track collisions for diagnostics when bucket already holds non-equal keys.
            for (int entryIdx = _buckets[bucketIdx]; entryIdx >= 0; entryIdx = _entries[entryIdx].NextInBucket)
            {
                ref readonly HashEntry candidate = ref _entries[entryIdx];
                if (candidate.Hash != hash)
                {
                    continue;
                }
                if (!_comparer.TryAreSqlKeysEqual(keyCells, candidate.Keys, out bool equal, out failure))
                {
                    return false;
                }
                if (!equal)
                {
                    HashCollisionCount++;
                }
            }
        }

        if (_count >= _resizeThreshold)
        {
            if (!TryRehashWithPeakReservation(out bool budgetExhausted, out failure))
            {
                if (failure is not null)
                {
                    return false;
                }
                if (budgetExhausted)
                {
                    if (!TransitionToSpillContinuation(freezeResident: !_allowDuplicates && _count > 0, out failure))
                    {
                        return false;
                    }
                    return TryInsertIntoContinuation(keyCells, payloadCells, orderToken, insertionSeq, provenanceHandle, out inserted, out failure);
                }
            }
            bucketIdx = (int)(hash & (ulong)(_buckets.Length - 1));
        }

        NativeVariant[] ownedKeys = CopyCells(keyCells);
        NativeVariant[] ownedPayload = CopyCells(payloadCells);
        long valueBytes = checked(TempRecordCodec.EstimateOwnedBytes(ownedKeys) + TempRecordCodec.EstimateOwnedBytes(ownedPayload));
        if (!_budget.TryReserve(BudgetAccount.RowValueOwners, valueBytes, out BudgetLease payloadLease))
        {
            ReleaseCells(ownedKeys);
            ReleaseCells(ownedPayload);
            if (!TransitionToSpillContinuation(freezeResident: !_allowDuplicates && _count > 0, out failure))
            {
                return false;
            }
            return TryInsertIntoContinuation(keyCells, payloadCells, orderToken, insertionSeq, provenanceHandle, out inserted, out failure);
        }

        int newIndex = _count++;
        _entries[newIndex] = new HashEntry
        {
            Hash = hash,
            NextInBucket = _buckets[bucketIdx],
            Keys = ownedKeys,
            Payload = ownedPayload,
            OrderToken = orderToken,
            InsertionSequence = insertionSeq,
            ProvenanceHandle = provenanceHandle,
        };
        _entryPayloadLeases[newIndex] = payloadLease;
        _buckets[bucketIdx] = newIndex;
        inserted = true;
        return true;
    }

    /// <summary>
    /// Open a streaming ascending cursor over all entries in ascending SQL key order (deduplicating when
    /// <see cref="_allowDuplicates"/> is false, preserving all bag duplicates in <c>(SQL key, OrderToken)</c> order
    /// when <see cref="_allowDuplicates"/> is true) with bounded per-record <see cref="BudgetLease"/> accounting.
    /// </summary>
    public bool TryDrainAscending([NotNullWhen(true)] out HashDrainCursor? cursor, out SqlFailure? failure)
    {
        cursor = null;
        failure = null;
        if (_disposed)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.HashDisposed", "hash table is disposed");
            return false;
        }
        if (_finished)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.HashFinished", "Finish already called");
            return false;
        }
        if (_cancellation.IsCancellationRequested)
        {
            failure = SettleOnCancel();
            return false;
        }

        _finished = true;

        bool drainResidentDirectly = !_spilledToContinuation
            || (_residentFrozen && _count > 0 && (_spillSorter is null || (_spillSorter.SpilledRunCount == 0 && _spillSorter.ResidentCount == 0)));

        if (drainResidentDirectly)
        {
            if (_spillSorter is not null)
            {
                _spillSorter.Dispose();
                _spillSorter = null;
            }
            _residentFrozen = false;
            if (_count == 0)
            {
                ReleaseHashTables();
                cursor = HashDrainCursor.CreateEmpty(_comparer, _budget, _allowDuplicates, _duplicateValidator, _cancellation);
                return true;
            }

            int[] order = new int[_count];
            for (int i = 0; i < _count; i++)
            {
                order[i] = i;
            }
            SqlFailure? cmpFail = null;
            Array.Sort(order, (x, y) =>
            {
                if (cmpFail is not null)
                {
                    return 0;
                }
                if (!_comparer.TryCompare(_entries[x].Keys, _entries[y].Keys, out int c, out SqlFailure? f))
                {
                    cmpFail = f;
                    return 0;
                }
                if (c != 0)
                {
                    return c;
                }
                return _allowDuplicates
                    ? _entries[x].OrderToken.CompareTo(_entries[y].OrderToken)
                    : _entries[x].InsertionSequence.CompareTo(_entries[y].InsertionSequence);
            });
            if (cmpFail is not null)
            {
                failure = cmpFail;
                ReleaseHashTables();
                return false;
            }

            HashEntry[] ownedEntries = _entries;
            BudgetLease[] ownedLeases = _entryPayloadLeases;
            _count = 0;
            _entries = [];
            _buckets = [];
            _entryPayloadLeases = [];
            _budget.Release(ref _bucketDirLease);
            _budget.Release(ref _entryArenaLease);

            cursor = HashDrainCursor.CreateResident(_comparer, _budget, _allowDuplicates, _duplicateValidator, ownedEntries, order, ownedLeases, _cancellation);
            return true;
        }

        if (_residentFrozen)
        {
            if (!FlushFrozenResidentToSorter(out failure))
            {
                _spillSorter?.Dispose();
                _spillSorter = null;
                return false;
            }
        }

        if (_spillSorter is null)
        {
            cursor = HashDrainCursor.CreateEmpty(_comparer, _budget, _allowDuplicates, _duplicateValidator, _cancellation);
            return true;
        }

        int spilledRunsBeforeFinish = _spillSorter.SpilledRunCount;
        if (!_spillSorter.TryFinish(out SortMergeCursor? mergeCursor, out failure))
        {
            _spillSorter.Dispose();
            _spillSorter = null;
            return false;
        }

        _finalSpilledRunCount = Math.Max(spilledRunsBeforeFinish, _spillSorter.SpilledRunCount);
        _finalTotalSpillWriteBytes = _spillSorter.TotalSpillWriteBytes;
        _spillSorter.Dispose();
        _spillSorter = null;
        cursor = HashDrainCursor.CreateSpilled(
            _comparer,
            _budget,
            _allowDuplicates,
            _duplicateValidator,
            mergeCursor!,
            unwrapOrderToken: !_allowDuplicates,
            originalPayloadCount: _payloadCount,
            _cancellation);
        return true;
    }

    private bool TryRehashWithPeakReservation(out bool budgetExhausted, out SqlFailure? failure)
    {
        budgetExhausted = false;
        failure = null;

        int newCap;
        long newBucketBytes;
        long newEntryBytes;
        try
        {
            newCap = checked(_buckets.Length * 2);
            newBucketBytes = checked(newCap * BucketSlotBytes);
            newEntryBytes = checked(newCap * EntryArenaStrideBytes);
        }
        catch (OverflowException)
        {
            budgetExhausted = true;
            return false;
        }

        if (!_budget.TryReserve(BudgetAccount.ResidentDirectories, newBucketBytes, out BudgetLease newBucketLease))
        {
            budgetExhausted = true;
            return false;
        }
        if (!_budget.TryReserve(BudgetAccount.ResidentDirectories, newEntryBytes, out BudgetLease newEntryLease))
        {
            _budget.Release(ref newBucketLease);
            budgetExhausted = true;
            return false;
        }

        int[] newBuckets = new int[newCap];
        Array.Fill(newBuckets, -1);
        var newEntries = new HashEntry[newCap];
        var newPayloadLeases = new BudgetLease[newCap];
        Array.Copy(_entries, 0, newEntries, 0, _count);
        Array.Copy(_entryPayloadLeases, 0, newPayloadLeases, 0, _count);

        int mask = newCap - 1;
        for (int i = 0; i < _count; i++)
        {
            int b = (int)(newEntries[i].Hash & (ulong)mask);
            newEntries[i].NextInBucket = newBuckets[b];
            newBuckets[b] = i;
        }

        _buckets = newBuckets;
        _entries = newEntries;
        _entryPayloadLeases = newPayloadLeases;
        _resizeThreshold = (newCap * 3) / 4;

        _budget.Release(ref _bucketDirLease);
        _budget.Release(ref _entryArenaLease);
        _bucketDirLease = newBucketLease;
        _entryArenaLease = newEntryLease;
        RehashCount++;
        return true;
    }

    private int ContinuationPayloadCount => _allowDuplicates ? _payloadCount : _payloadCount + 1;

    private bool TryProbeUniqueBucket(
        int bucketIdx,
        ulong hash,
        ReadOnlySpan<NativeVariant> keyCells,
        out bool foundDuplicate,
        out SqlFailure? failure)
    {
        foundDuplicate = false;
        failure = null;
        for (int entryIdx = _buckets[bucketIdx]; entryIdx >= 0; entryIdx = _entries[entryIdx].NextInBucket)
        {
            ref readonly HashEntry candidate = ref _entries[entryIdx];
            if (candidate.Hash != hash)
            {
                continue;
            }
            if (!_comparer.TryAreSqlKeysEqual(keyCells, candidate.Keys, out bool equal, out failure))
            {
                return false;
            }
            if (!equal)
            {
                HashCollisionCount++;
                continue;
            }
            if (_duplicateValidator is not null)
            {
                NativeVariant[] incoming = CopyCells(keyCells);
                try
                {
                    SqlFailure? dupFail = _duplicateValidator(candidate.Keys, incoming);
                    if (dupFail is not null)
                    {
                        failure = dupFail;
                        return false;
                    }
                }
                finally
                {
                    ReleaseCells(incoming);
                }
            }
            foundDuplicate = true;
            return true;
        }
        return true;
    }

    private bool TransitionToSpillContinuation(bool freezeResident, out SqlFailure? failure, bool allowInMemorySorter = false)
    {
        failure = null;
        if (_spilledToContinuation)
        {
            return true;
        }
        if (_tempStore is null && !allowInMemorySorter)
        {
            failure = SqlFailure.ResourceExceeded(
                SqlPhase.Open,
                "Resource.HashBudgetExceeded",
                "hash table budget exhausted and no ISqlTempStore was provided for spill continuation");
            return false;
        }

        _spilledToContinuation = true;
        _spillSorter = new ExternalMergeSort(
            _comparer,
            _keyCount,
            ContinuationPayloadCount,
            _budget,
            _tempStore,
            _options,
            tieSign: 1,
            _keyDescriptorId,
            _schemaVersion,
            _executionIncarnation,
            _cancellation);

        if (_count == 0)
        {
            ReleaseHashTables();
            return true;
        }

        if (freezeResident && !_allowDuplicates)
        {
            // Keep the resident hash directory frozen so subsequent TryInsert calls probe already-resident keys first,
            // preserving exact inserted-flag and _duplicateValidator equivalence without spilling resident duplicates
            // (II-11 §20, T-SQL-60, BUG-CRB-050).
            _residentFrozen = true;
            return true;
        }

        return FlushFrozenResidentToSorter(out failure);
    }

    private bool FlushFrozenResidentToSorter(out SqlFailure? failure)
    {
        failure = null;
        _residentFrozen = false;
        int acceptedCount = _count;
        if (acceptedCount == 0)
        {
            ReleaseHashTables();
            return true;
        }
        if (_spillSorter is null)
        {
            if (_tempStore is null)
            {
                failure = SqlFailure.ResourceExceeded(
                    SqlPhase.Open,
                    "Resource.HashBudgetExceeded",
                    "hash table budget exhausted and no ISqlTempStore was provided for spill continuation");
                ReleaseHashTables();
                return false;
            }
            _spillSorter = new ExternalMergeSort(
                _comparer,
                _keyCount,
                ContinuationPayloadCount,
                _budget,
                _tempStore,
                _options,
                tieSign: 1,
                _keyDescriptorId,
                _schemaVersion,
                _executionIncarnation,
                _cancellation);
        }

        // Release hash directory arrays/leases upfront, but keep each entry's payload BudgetLease active
        // until _spillSorter.TryAdd has accepted that entry so live cells never drop out of budget accounting.
        HashEntry[] transferEntries = _entries;
        BudgetLease[] transferLeases = _entryPayloadLeases;
        _count = 0;
        _entries = [];
        _buckets = [];
        _entryPayloadLeases = [];
        _budget.Release(ref _bucketDirLease);
        _budget.Release(ref _entryArenaLease);

        int i = 0;
        try
        {
            for (; i < acceptedCount; i++)
            {
                if (!TryAddToSorter(
                        transferEntries[i].Keys,
                        transferEntries[i].Payload,
                        transferEntries[i].OrderToken,
                        transferEntries[i].InsertionSequence,
                        transferEntries[i].ProvenanceHandle,
                        out failure))
                {
                    return false;
                }
                ReleaseCells(transferEntries[i].Keys);
                ReleaseCells(transferEntries[i].Payload);
                transferEntries[i].Keys = [];
                transferEntries[i].Payload = [];
                BudgetLease l = transferLeases[i];
                _budget.Release(ref l);
                transferLeases[i] = default;
            }
            return true;
        }
        finally
        {
            for (int j = i; j < acceptedCount; j++)
            {
                ReleaseCells(transferEntries[j].Keys);
                ReleaseCells(transferEntries[j].Payload);
                BudgetLease l = transferLeases[j];
                _budget.Release(ref l);
                transferLeases[j] = default;
            }
        }
    }

    private bool TryAddToSorter(
        ReadOnlySpan<NativeVariant> keyCells,
        ReadOnlySpan<NativeVariant> payloadCells,
        long orderToken,
        long insertionSeq,
        uint provenanceHandle,
        out SqlFailure? failure)
    {
        if (_allowDuplicates)
        {
            return _spillSorter!.TryAdd(keyCells, payloadCells, orderToken, provenanceHandle, out failure);
        }

        // Unique mode tie-breaks duplicates strictly by monotonic insertionSeq while carrying caller orderToken
        // in the trailing payload slot so resident and spilled winners always match (II-11 §20, BUG-CRB-050).
        var wrappedPayload = new NativeVariant[_payloadCount + 1];
        if (_payloadCount > 0)
        {
            payloadCells.CopyTo(wrappedPayload);
        }
        wrappedPayload[_payloadCount] = new NativeVariant { Vt = (ushort)VarType.I8, Int64 = orderToken };
        return _spillSorter!.TryAdd(keyCells, wrappedPayload, insertionSeq, provenanceHandle, out failure);
    }

    private bool TryInsertIntoContinuation(
        ReadOnlySpan<NativeVariant> keyCells,
        ReadOnlySpan<NativeVariant> payloadCells,
        long orderToken,
        long insertionSeq,
        uint provenanceHandle,
        out bool inserted,
        out SqlFailure? failure,
        bool allowInMemorySorter = false)
    {
        inserted = false;
        failure = null;
        if (_spillSorter is null)
        {
            if (_tempStore is null && !allowInMemorySorter)
            {
                failure = SqlFailure.ResourceExceeded(
                    SqlPhase.Open,
                    "Resource.HashBudgetExceeded",
                    "hash table budget exhausted and no ISqlTempStore was provided");
                return false;
            }
            _spillSorter = new ExternalMergeSort(
                _comparer,
                _keyCount,
                ContinuationPayloadCount,
                _budget,
                _tempStore,
                _options,
                tieSign: 1,
                _keyDescriptorId,
                _schemaVersion,
                _executionIncarnation,
                _cancellation);
        }
        if (!TryAddToSorter(keyCells, payloadCells, orderToken, insertionSeq, provenanceHandle, out failure))
        {
            if (_residentFrozen && failure?.Kind == SqlFailureKind.ResourceLimit)
            {
                // Budget pressure while frozen resident table is still held: flush frozen entries into the sorter
                // to release directory memory and retry admitting the incoming record.
                if (!FlushFrozenResidentToSorter(out SqlFailure? flushFail))
                {
                    failure = flushFail;
                    return false;
                }
                if (!TryAddToSorter(keyCells, payloadCells, orderToken, insertionSeq, provenanceHandle, out failure))
                {
                    return false;
                }
            }
            else
            {
                return false;
            }
        }
        inserted = true;
        return true;
    }

    private SqlFailure SettleOnCancel()
    {
        ReleaseAll();
        if (_tempStore is not null)
        {
            TempSettlementReport report = _tempStore.CancelAndSettle();
            SqlFailure? sec = report.SecondaryFailures.Count > 0 ? report.SecondaryFailures[0] : null;
            return SqlFailure.Canceled(SqlPhase.Open, "query execution was canceled", sec);
        }
        return SqlFailure.Canceled(SqlPhase.Open);
    }

    private void ReleaseHashTables()
    {
        for (int i = 0; i < _count; i++)
        {
            ReleaseCells(_entries[i].Keys);
            ReleaseCells(_entries[i].Payload);
            BudgetLease l = _entryPayloadLeases[i];
            _budget.Release(ref l);
            _entryPayloadLeases[i] = default;
        }
        _count = 0;
        _entries = [];
        _buckets = [];
        _entryPayloadLeases = [];
        _budget.Release(ref _bucketDirLease);
        _budget.Release(ref _entryArenaLease);
    }

    private void ReleaseAll()
    {
        _residentFrozen = false;
        ReleaseHashTables();
        _spillSorter?.Dispose();
        _spillSorter = null;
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

    internal static void ReleaseCells(NativeVariant[] cells)
    {
        for (int i = 0; i < cells.Length; i++)
        {
            SelectValues.Clear(ref cells[i]);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ReleaseAll();
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Streaming ascending cursor over a finished <see cref="SpillableHashTable"/> or <see cref="SpillableHashDistinct"/>
/// (II-11 §20, T-SQL-31, T-SQL-32, T-SQL-60). Streams either resident sorted entries or a spilled
/// <see cref="SortMergeCursor"/> one record at a time with per-record <see cref="BudgetLease"/> accounting,
/// never materializing all spilled records into an unbudgeted list.
/// </summary>
public sealed class HashDrainCursor : IDisposable
{
    private readonly SqlKeyComparer _comparer;
    private readonly SqlExecutionBudget _budget;
    private readonly bool _allowDuplicates;
    private readonly Func<NativeVariant[], NativeVariant[], SqlFailure?>? _duplicateValidator;
    private readonly CancellationToken _cancellation;

    private SpillableHashTable.HashEntry[]? _residentEntries;
    private int[]? _residentOrder;
    private BudgetLease[]? _residentLeases;
    private int _residentPos;

    private SortMergeCursor? _mergeCursor;
    private bool _unwrapOrderToken;
    private int _originalPayloadCount;
    private bool _hasPending;
    private SortSpillRecord _pending;
    private BudgetLease _pendingLease;
    private bool _exhausted;
    private bool _disposed;

    private HashDrainCursor(
        SqlKeyComparer comparer,
        SqlExecutionBudget budget,
        bool allowDuplicates,
        Func<NativeVariant[], NativeVariant[], SqlFailure?>? duplicateValidator,
        CancellationToken cancellation)
    {
        _comparer = comparer;
        _budget = budget;
        _allowDuplicates = allowDuplicates;
        _duplicateValidator = duplicateValidator;
        _cancellation = cancellation;
    }

    internal static HashDrainCursor CreateEmpty(
        SqlKeyComparer comparer,
        SqlExecutionBudget budget,
        bool allowDuplicates,
        Func<NativeVariant[], NativeVariant[], SqlFailure?>? duplicateValidator,
        CancellationToken cancellation)
    {
        var cursor = new HashDrainCursor(comparer, budget, allowDuplicates, duplicateValidator, cancellation)
        {
            _exhausted = true,
        };
        return cursor;
    }

    internal static HashDrainCursor CreateResident(
        SqlKeyComparer comparer,
        SqlExecutionBudget budget,
        bool allowDuplicates,
        Func<NativeVariant[], NativeVariant[], SqlFailure?>? duplicateValidator,
        SpillableHashTable.HashEntry[] entries,
        int[] order,
        BudgetLease[] leases,
        CancellationToken cancellation)
    {
        return new HashDrainCursor(comparer, budget, allowDuplicates, duplicateValidator, cancellation)
        {
            _residentEntries = entries,
            _residentOrder = order,
            _residentLeases = leases,
            _residentPos = 0,
        };
    }

    internal static HashDrainCursor CreateSpilled(
        SqlKeyComparer comparer,
        SqlExecutionBudget budget,
        bool allowDuplicates,
        Func<NativeVariant[], NativeVariant[], SqlFailure?>? duplicateValidator,
        SortMergeCursor mergeCursor,
        bool unwrapOrderToken,
        int originalPayloadCount,
        CancellationToken cancellation)
    {
        return new HashDrainCursor(comparer, budget, allowDuplicates, duplicateValidator, cancellation)
        {
            _mergeCursor = mergeCursor,
            _unwrapOrderToken = unwrapOrderToken,
            _originalPayloadCount = originalPayloadCount,
        };
    }

    public bool TryNext(out SortSpillRecord record, out SqlFailure? failure)
    {
        record = default;
        failure = null;
        if (_disposed)
        {
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.CursorDisposed", "hash drain cursor is disposed");
            return false;
        }
        if (_cancellation.IsCancellationRequested)
        {
            ClearPending();
            ReleaseRemainingResident();
            _mergeCursor?.Dispose();
            _mergeCursor = null;
            _exhausted = true;
            failure = SqlFailure.Canceled(SqlPhase.Open);
            return false;
        }
        if (_exhausted)
        {
            return false;
        }

        if (_residentEntries is not null)
        {
            if (_residentPos >= _residentOrder!.Length)
            {
                _exhausted = true;
                return false;
            }
            int idx = _residentOrder[_residentPos++];
            record = new SortSpillRecord
            {
                KeyCells = _residentEntries[idx].Keys,
                PayloadCells = _residentEntries[idx].Payload,
                OrderToken = _residentEntries[idx].OrderToken,
                ProvenanceHandle = _residentEntries[idx].ProvenanceHandle,
            };
            _residentEntries[idx].Keys = [];
            _residentEntries[idx].Payload = [];
            BudgetLease l = _residentLeases![idx];
            _budget.Release(ref l);
            _residentLeases[idx] = default;
            return true;
        }

        if (_mergeCursor is null)
        {
            _exhausted = true;
            return false;
        }

        if (_allowDuplicates)
        {
            try
            {
                if (!_mergeCursor.TryNext(out record, out failure))
                {
                    _exhausted = true;
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                _exhausted = true;
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.HashDrainFailed", ex.Message);
                return false;
            }
        }

        try
        {
            if (!_hasPending)
            {
                if (!_mergeCursor.TryNext(out SortSpillRecord first, out failure))
                {
                    _exhausted = true;
                    return false;
                }
                _pending = first;
                _hasPending = true;
            }

            while (true)
            {
                if (_cancellation.IsCancellationRequested)
                {
                    ClearPending();
                    _mergeCursor.Dispose();
                    _mergeCursor = null;
                    _exhausted = true;
                    failure = SqlFailure.Canceled(SqlPhase.Open);
                    return false;
                }

                // Release the 1-record representative lease while advancing _mergeCursor so RunCursor's transient
                // frame buffer can fit under tight budgets; AcquirePendingLease re-accounts for _pending on return.
                _budget.Release(ref _pendingLease);
                if (!_mergeCursor.TryNext(out SortSpillRecord next, out failure))
                {
                    if (failure is not null)
                    {
                        ClearPending();
                        _exhausted = true;
                        return false;
                    }
                    record = TakePending();
                    _exhausted = true;
                    return true;
                }

                if (!_comparer.TryAreSqlKeysEqual(_pending.KeyCells, next.KeyCells, out bool equal, out failure))
                {
                    next.Dispose();
                    ClearPending();
                    _exhausted = true;
                    return false;
                }
                if (equal)
                {
                    if (_duplicateValidator is not null)
                    {
                        SqlFailure? dupFail = _duplicateValidator(_pending.KeyCells, next.KeyCells);
                        if (dupFail is not null)
                        {
                            failure = dupFail;
                            next.Dispose();
                            ClearPending();
                            _exhausted = true;
                            return false;
                        }
                    }
                    next.Dispose();
                    continue;
                }

                record = TakePending();
                _pending = next;
                _hasPending = true;
                AcquirePendingLease(in _pending);
                return true;
            }
        }
        catch (Exception ex)
        {
            record.Dispose();
            record = default;
            ClearPending();
            _exhausted = true;
            failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.HashDrainFailed", ex.Message);
            return false;
        }
    }

    private void AcquirePendingLease(in SortSpillRecord rec)
    {
        _budget.Release(ref _pendingLease);
        long bytes = checked(TempRecordCodec.EstimateOwnedBytes(rec.KeyCells) + TempRecordCodec.EstimateOwnedBytes(rec.PayloadCells));
        if (bytes <= 0)
        {
            return;
        }
        // Account for the single buffered representative; under tiny stress budgets where RunCursor merge buffers
        // leave less than one record of headroom, clamp to remaining ordinary bytes rather than failing a valid 1-record stream.
        if (!_budget.TryReserve(BudgetAccount.RowValueOwners, bytes, out _pendingLease))
        {
            long avail = _budget.OrdinaryRemainingBytes;
            if (avail > 0)
            {
                _ = _budget.TryReserve(BudgetAccount.RowValueOwners, avail, out _pendingLease);
            }
        }
    }

    private SortSpillRecord TakePending()
    {
        SortSpillRecord rec = _pending;
        _pending = default;
        _hasPending = false;
        _budget.Release(ref _pendingLease);
        if (_unwrapOrderToken)
        {
            long origOrderToken = rec.PayloadCells[_originalPayloadCount].Int64;
            NativeVariant[] trimmed = _originalPayloadCount == 0 ? [] : new NativeVariant[_originalPayloadCount];
            if (_originalPayloadCount > 0)
            {
                Array.Copy(rec.PayloadCells, 0, trimmed, 0, _originalPayloadCount);
            }
            rec.PayloadCells = trimmed;
            rec.OrderToken = origOrderToken;
        }
        return rec;
    }

    private void ClearPending()
    {
        if (_hasPending)
        {
            _pending.Dispose();
            _pending = default;
            _hasPending = false;
        }
        _budget.Release(ref _pendingLease);
    }

    private void ReleaseRemainingResident()
    {
        if (_residentEntries is null || _residentOrder is null || _residentLeases is null)
        {
            return;
        }
        for (int i = _residentPos; i < _residentOrder.Length; i++)
        {
            int idx = _residentOrder[i];
            SpillableHashTable.ReleaseCells(_residentEntries[idx].Keys);
            SpillableHashTable.ReleaseCells(_residentEntries[idx].Payload);
            _residentEntries[idx].Keys = [];
            _residentEntries[idx].Payload = [];
            BudgetLease l = _residentLeases[idx];
            _budget.Release(ref l);
            _residentLeases[idx] = default;
        }
        _residentPos = _residentOrder.Length;
        _residentEntries = null;
        _residentOrder = null;
        _residentLeases = null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ClearPending();
        ReleaseRemainingResident();
        _mergeCursor?.Dispose();
        _mergeCursor = null;
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Bounded hash-based duplicate eliminator with hash-to-spill continuation into <see cref="ExternalMergeSort"/>
/// (II-11 §20, T-SQL-31, T-SQL-32, T-SQL-60).
/// </summary>
public sealed class SpillableHashDistinct : IDisposable
{
    private readonly SpillableHashTable _table;

    public SpillableHashDistinct(
        SqlKeyComparer comparer,
        int keyCount,
        int payloadCount,
        SqlExecutionBudget budget,
        ISqlTempStore? tempStore,
        SqlExecutionOptions? options = null,
        IReadOnlyList<SqlKeyColumnSpec>? keySpecs = null,
        Func<NativeVariant[], NativeVariant[], SqlFailure?>? duplicateValidator = null,
        uint keyDescriptorId = 1,
        uint schemaVersion = 1,
        ulong executionIncarnation = 1,
        CancellationToken cancellation = default)
    {
        _table = new SpillableHashTable(
            comparer,
            keyCount,
            payloadCount,
            budget,
            tempStore,
            allowDuplicates: false,
            options,
            keySpecs,
            duplicateValidator,
            keyDescriptorId,
            schemaVersion,
            executionIncarnation,
            cancellation);
    }

    public ulong HashSeed => _table.HashSeed;

    public bool SpilledToContinuation => _table.SpilledToContinuation;

    public int ResidentDistinctCount => _table.ResidentEntryCount;

    public long HashCollisionCount => _table.HashCollisionCount;

    public int RehashCount => _table.RehashCount;

    public int SpilledRunCount => _table.SpilledRunCount;

    public long TotalSpillWriteBytes => _table.TotalSpillWriteBytes;

    public bool TryInsert(
        ReadOnlySpan<NativeVariant> keyCells,
        ReadOnlySpan<NativeVariant> payloadCells,
        long orderToken,
        uint provenanceHandle,
        out bool inserted,
        out SqlFailure? failure) =>
        _table.TryInsert(keyCells, payloadCells, orderToken, provenanceHandle, out inserted, out failure);

    public bool TryDrainAscending([NotNullWhen(true)] out HashDrainCursor? cursor, out SqlFailure? failure) =>
        _table.TryDrainAscending(out cursor, out failure);

    public void Dispose() => _table.Dispose();
}
