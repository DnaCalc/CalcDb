using CalcDb.Values;
using CalcDb.Values.Scalar;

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
    private bool _spilledToContinuation;
    private ExternalMergeSort? _spillSorter;
    private bool _finished;
    private bool _disposed;

    private struct HashEntry
    {
        public ulong Hash;
        public int NextInBucket;
        public NativeVariant[] Keys;
        public NativeVariant[] Payload;
        public long OrderToken;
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

    public int SpilledRunCount => _spillSorter?.SpilledRunCount ?? 0;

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

        if (_spilledToContinuation)
        {
            return TryInsertIntoContinuation(keyCells, payloadCells, orderToken, provenanceHandle, out inserted, out failure);
        }

        if (!RelationalHash.TryHashTuple(keyCells, _collation, _hashSeed, out ulong hash, _keySpecs))
        {
            if (!TransitionToSpillContinuation(out failure))
            {
                return false;
            }
            return TryInsertIntoContinuation(keyCells, payloadCells, orderToken, provenanceHandle, out inserted, out failure);
        }

        int bucketIdx = (int)(hash & (ulong)(_buckets.Length - 1));
        if (!_allowDuplicates)
        {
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
                    if (!TransitionToSpillContinuation(out failure))
                    {
                        return false;
                    }
                    return TryInsertIntoContinuation(keyCells, payloadCells, orderToken, provenanceHandle, out inserted, out failure);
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
            if (!TransitionToSpillContinuation(out failure))
            {
                return false;
            }
            return TryInsertIntoContinuation(keyCells, payloadCells, orderToken, provenanceHandle, out inserted, out failure);
        }

        int newIndex = _count++;
        _entries[newIndex] = new HashEntry
        {
            Hash = hash,
            NextInBucket = _buckets[bucketIdx],
            Keys = ownedKeys,
            Payload = ownedPayload,
            OrderToken = orderToken,
            ProvenanceHandle = provenanceHandle,
        };
        _entryPayloadLeases[newIndex] = payloadLease;
        _buckets[bucketIdx] = newIndex;
        inserted = true;
        return true;
    }

    /// <summary>
    /// Drain all entries in ascending SQL key order (deduplicating when <see cref="_allowDuplicates"/> is false,
    /// preserving all bag duplicates in <c>(SQL key, OrderToken)</c> order when <see cref="_allowDuplicates"/> is true).
    /// </summary>
    public bool TryDrainAscending(out List<SortSpillRecord> results, out SqlFailure? failure)
    {
        results = [];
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

        if (!_spilledToContinuation)
        {
            if (_count == 0)
            {
                ReleaseHashTables();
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
                return c != 0 ? c : _entries[x].OrderToken.CompareTo(_entries[y].OrderToken);
            });
            if (cmpFail is not null)
            {
                failure = cmpFail;
                ReleaseHashTables();
                return false;
            }

            results = new List<SortSpillRecord>(_count);
            for (int i = 0; i < order.Length; i++)
            {
                int idx = order[i];
                results.Add(new SortSpillRecord
                {
                    KeyCells = _entries[idx].Keys,
                    PayloadCells = _entries[idx].Payload,
                    OrderToken = _entries[idx].OrderToken,
                    ProvenanceHandle = _entries[idx].ProvenanceHandle,
                });
                _entries[idx].Keys = [];
                _entries[idx].Payload = [];
                BudgetLease l = _entryPayloadLeases[idx];
                _budget.Release(ref l);
                _entryPayloadLeases[idx] = default;
            }
            _count = 0;
            ReleaseHashTables();
            return true;
        }

        if (_spillSorter is null)
        {
            return true;
        }

        if (!_spillSorter.TryFinish(out SortMergeCursor? cursor, out failure))
        {
            _spillSorter.Dispose();
            _spillSorter = null;
            return false;
        }

        using SortMergeCursor activeCursor = cursor!;
        if (_allowDuplicates)
        {
            try
            {
                while (activeCursor.TryNext(out SortSpillRecord next, out failure))
                {
                    results.Add(next);
                }
                if (failure is not null)
                {
                    DisposeList(results);
                    return false;
                }
            }
            catch (Exception ex)
            {
                DisposeList(results);
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.HashDrainFailed", ex.Message);
                return false;
            }
        }
        else
        {
            SortSpillRecord? currentRep = null;
            try
            {
                while (activeCursor.TryNext(out SortSpillRecord next, out failure))
                {
                    if (currentRep is not { } rep)
                    {
                        currentRep = next;
                        continue;
                    }

                    if (!_comparer.TryAreSqlKeysEqual(rep.KeyCells, next.KeyCells, out bool equal, out failure))
                    {
                        next.Dispose();
                        rep.Dispose();
                        DisposeList(results);
                        return false;
                    }
                    if (equal)
                    {
                        if (_duplicateValidator is not null)
                        {
                            SqlFailure? dupFail = _duplicateValidator(rep.KeyCells, next.KeyCells);
                            if (dupFail is not null)
                            {
                                failure = dupFail;
                                next.Dispose();
                                rep.Dispose();
                                DisposeList(results);
                                return false;
                            }
                        }
                        next.Dispose();
                        continue;
                    }
                    results.Add(rep);
                    currentRep = next;
                }
                if (failure is not null)
                {
                    currentRep?.Dispose();
                    DisposeList(results);
                    return false;
                }
                if (currentRep is { } lastRep)
                {
                    results.Add(lastRep);
                }
            }
            catch (Exception ex)
            {
                currentRep?.Dispose();
                DisposeList(results);
                failure = SqlFailure.TempWork(SqlPhase.Open, "TempWork.HashDrainFailed", ex.Message);
                return false;
            }
        }

        _spillSorter.Dispose();
        _spillSorter = null;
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

    private bool TransitionToSpillContinuation(out SqlFailure? failure)
    {
        failure = null;
        if (_spilledToContinuation)
        {
            return true;
        }
        if (_tempStore is null)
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
            _payloadCount,
            _budget,
            _tempStore,
            _options,
            tieSign: 1,
            _keyDescriptorId,
            _schemaVersion,
            _executionIncarnation,
            _cancellation);

        int acceptedCount = _count;
        if (acceptedCount == 0)
        {
            ReleaseHashTables();
            return true;
        }

        var transferKeys = new NativeVariant[acceptedCount][];
        var transferPayload = new NativeVariant[acceptedCount][];
        var transferTokens = new long[acceptedCount];
        var transferProv = new uint[acceptedCount];
        for (int i = 0; i < acceptedCount; i++)
        {
            transferKeys[i] = _entries[i].Keys;
            transferPayload[i] = _entries[i].Payload;
            transferTokens[i] = _entries[i].OrderToken;
            transferProv[i] = _entries[i].ProvenanceHandle;
            _entries[i].Keys = [];
            _entries[i].Payload = [];
            BudgetLease l = _entryPayloadLeases[i];
            _budget.Release(ref l);
            _entryPayloadLeases[i] = default;
        }
        _count = 0;
        ReleaseHashTables();

        try
        {
            for (int i = 0; i < acceptedCount; i++)
            {
                if (!_spillSorter.TryAdd(transferKeys[i], transferPayload[i], transferTokens[i], transferProv[i], out failure))
                {
                    return false;
                }
            }
            return true;
        }
        finally
        {
            for (int i = 0; i < acceptedCount; i++)
            {
                ReleaseCells(transferKeys[i]);
                ReleaseCells(transferPayload[i]);
            }
        }
    }

    private bool TryInsertIntoContinuation(
        ReadOnlySpan<NativeVariant> keyCells,
        ReadOnlySpan<NativeVariant> payloadCells,
        long orderToken,
        uint provenanceHandle,
        out bool inserted,
        out SqlFailure? failure)
    {
        inserted = false;
        failure = null;
        if (_spillSorter is null)
        {
            if (_tempStore is null)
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
                _payloadCount,
                _budget,
                _tempStore,
                _options,
                tieSign: 1,
                _keyDescriptorId,
                _schemaVersion,
                _executionIncarnation,
                _cancellation);
        }
        if (!_spillSorter.TryAdd(keyCells, payloadCells, orderToken, provenanceHandle, out failure))
        {
            return false;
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

    private static void ReleaseCells(NativeVariant[] cells)
    {
        for (int i = 0; i < cells.Length; i++)
        {
            SelectValues.Clear(ref cells[i]);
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

    public bool TryInsert(
        ReadOnlySpan<NativeVariant> keyCells,
        ReadOnlySpan<NativeVariant> payloadCells,
        long orderToken,
        uint provenanceHandle,
        out bool inserted,
        out SqlFailure? failure) =>
        _table.TryInsert(keyCells, payloadCells, orderToken, provenanceHandle, out inserted, out failure);

    public bool TryDrainAscending(out List<SortSpillRecord> results, out SqlFailure? failure) =>
        _table.TryDrainAscending(out results, out failure);

    public void Dispose() => _table.Dispose();
}
