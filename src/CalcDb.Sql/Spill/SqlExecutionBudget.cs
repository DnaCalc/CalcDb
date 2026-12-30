namespace CalcDb.Sql.Spill;

/// <summary>
/// Separate accounting buckets under one <see cref="SqlExecutionBudget"/> execution owner (II-11 §21, T-SQL-58, T-SQL-61).
/// Ordinary accounts share the query's ordinary allowance across overlapping live operators; <see cref="CleanupReserve"/>
/// is isolated so teardown and settlement work remain possible after ordinary budget exhaustion.
/// </summary>
public enum BudgetAccount : byte
{
    OperatorState = 0,
    RowValueOwners = 1,
    ComparisonScratch = 2,
    TempRecords = 3,
    ResidentDirectories = 4,
    CleanupReserve = 5,
}

/// <summary>An owned byte reservation against a <see cref="SqlExecutionBudget"/> account.</summary>
public readonly record struct BudgetLease(BudgetAccount Account, long Bytes, ulong LeaseId)
{
    public bool IsActive => LeaseId != 0;
}

/// <summary>
/// Single execution-wide memory and staging budget owner (II-11 §21). Refuses unbudgeted overlap between blocking
/// operators, enforces optional resident directory caps, tracks peaks per account, and keeps <see cref="BudgetAccount.CleanupReserve"/>
/// available after ordinary accounts are exhausted.
/// </summary>
public sealed class SqlExecutionBudget
{
    private const int AccountCount = 6;
    private readonly Lock _lock = new();
    private readonly long[] _used = new long[AccountCount];
    private readonly long[] _peak = new long[AccountCount];
    private readonly HashSet<ulong> _activeLeases = [];
    private readonly Dictionary<ulong, string> _activeOperators = [];
    private ulong _nextLeaseId = 1;
    private ulong _nextOperatorId = 1;

    public SqlExecutionBudget(
        long ordinaryLimitBytes,
        long cleanupReserveBytes = 64 * 1024,
        long? residentDirectoryLimitBytes = null)
    {
        if (ordinaryLimitBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ordinaryLimitBytes), "Ordinary limit cannot be negative.");
        }
        if (cleanupReserveBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(cleanupReserveBytes), "Cleanup reserve cannot be negative.");
        }
        if (residentDirectoryLimitBytes is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(residentDirectoryLimitBytes), "Resident directory limit cannot be negative.");
        }

        OrdinaryLimitBytes = ordinaryLimitBytes;
        CleanupReserveBytes = cleanupReserveBytes;
        ResidentDirectoryLimitBytes = residentDirectoryLimitBytes;
    }

    public long OrdinaryLimitBytes { get; }

    public long CleanupReserveBytes { get; }

    public long? ResidentDirectoryLimitBytes { get; }

    public long OrdinaryUsedBytes
    {
        get
        {
            lock (_lock)
            {
                return OrdinaryUsedUnsafe();
            }
        }
    }

    public long OrdinaryRemainingBytes
    {
        get
        {
            lock (_lock)
            {
                return OrdinaryLimitBytes - OrdinaryUsedUnsafe();
            }
        }
    }

    public long CleanupUsedBytes
    {
        get
        {
            lock (_lock)
            {
                return _used[(int)BudgetAccount.CleanupReserve];
            }
        }
    }

    public long CleanupRemainingBytes
    {
        get
        {
            lock (_lock)
            {
                return CleanupReserveBytes - _used[(int)BudgetAccount.CleanupReserve];
            }
        }
    }

    public long PeakOrdinaryUsedBytes
    {
        get
        {
            lock (_lock)
            {
                return PeakOrdinaryUnsafe;
            }
        }
    }

    private long PeakOrdinaryUnsafe { get; set; }

    public int ActiveOperatorCount
    {
        get
        {
            lock (_lock)
            {
                return _activeOperators.Count;
            }
        }
    }

    public long GetUsed(BudgetAccount account)
    {
        lock (_lock)
        {
            return _used[(int)account];
        }
    }

    public long GetPeak(BudgetAccount account)
    {
        lock (_lock)
        {
            return _peak[(int)account];
        }
    }

    /// <summary>
    /// Register a live operator scope under this execution owner so overlapping blocking operators share
    /// <see cref="OrdinaryLimitBytes"/> rather than claiming separate independent budgets.
    /// </summary>
    public OperatorScope RegisterOperator(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        lock (_lock)
        {
            ulong id = _nextOperatorId++;
            _activeOperators[id] = name;
            return new OperatorScope(this, id);
        }
    }

    /// <summary>
    /// Attempt to reserve <paramref name="bytes"/> from <paramref name="account"/>. Returns <c>false</c> cleanly on
    /// arithmetic overflow or limit exhaustion without modifying any existing accounting.
    /// </summary>
    public bool TryReserve(BudgetAccount account, long bytes, out BudgetLease lease)
    {
        lease = default;
        if (bytes < 0)
        {
            return false;
        }
        lock (_lock)
        {
            if (!CanAddUnsafe(account, bytes))
            {
                return false;
            }
            if (bytes == 0)
            {
                ulong emptyId = _nextLeaseId++;
                _activeLeases.Add(emptyId);
                lease = new BudgetLease(account, 0, emptyId);
                return true;
            }
            AddUsageUnsafe(account, bytes);
            ulong id = _nextLeaseId++;
            _activeLeases.Add(id);
            lease = new BudgetLease(account, bytes, id);
            return true;
        }
    }

    /// <summary>
    /// Atomically resize an active reservation to <paramref name="newBytes"/>. If growing exceeds the budget,
    /// leaves <paramref name="lease"/> unchanged and returns <c>false</c>.
    /// </summary>
    public bool TryResize(ref BudgetLease lease, long newBytes)
    {
        if (newBytes < 0 || !lease.IsActive)
        {
            return false;
        }
        lock (_lock)
        {
            if (!_activeLeases.Contains(lease.LeaseId))
            {
                return false;
            }
            long delta = newBytes - lease.Bytes;
            if (delta == 0)
            {
                return true;
            }
            if (delta > 0)
            {
                if (!CanAddUnsafe(lease.Account, delta))
                {
                    return false;
                }
                AddUsageUnsafe(lease.Account, delta);
            }
            else
            {
                SubtractUsageUnsafe(lease.Account, -delta);
            }
            lease = lease with { Bytes = newBytes };
            return true;
        }
    }

    /// <summary>Release <paramref name="lease"/> idempotently.</summary>
    public void Release(ref BudgetLease lease)
    {
        if (!lease.IsActive)
        {
            return;
        }
        lock (_lock)
        {
            if (_activeLeases.Remove(lease.LeaseId) && lease.Bytes > 0)
            {
                SubtractUsageUnsafe(lease.Account, lease.Bytes);
            }
        }
        lease = default;
    }

    private long OrdinaryUsedUnsafe()
    {
        long total = 0;
        for (int i = 0; i < (int)BudgetAccount.CleanupReserve; i++)
        {
            total += _used[i];
        }
        return total;
    }

    private bool CanAddUnsafe(BudgetAccount account, long delta)
    {
        if (delta == 0)
        {
            return true;
        }
        try
        {
            if (account == BudgetAccount.CleanupReserve)
            {
                long nextCleanup = checked(_used[(int)BudgetAccount.CleanupReserve] + delta);
                return nextCleanup <= CleanupReserveBytes;
            }

            long nextAccount = checked(_used[(int)account] + delta);
            if (account == BudgetAccount.ResidentDirectories
                && ResidentDirectoryLimitBytes is long dirCap
                && nextAccount > dirCap)
            {
                return false;
            }
            long nextOrdinary = checked(OrdinaryUsedUnsafe() + delta);
            return nextOrdinary <= OrdinaryLimitBytes;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private void AddUsageUnsafe(BudgetAccount account, long delta)
    {
        int idx = (int)account;
        _used[idx] = checked(_used[idx] + delta);
        if (_used[idx] > _peak[idx])
        {
            _peak[idx] = _used[idx];
        }
        if (account != BudgetAccount.CleanupReserve)
        {
            long ord = OrdinaryUsedUnsafe();
            if (ord > PeakOrdinaryUnsafe)
            {
                PeakOrdinaryUnsafe = ord;
            }
        }
    }

    private void SubtractUsageUnsafe(BudgetAccount account, long delta)
    {
        int idx = (int)account;
        _used[idx] = Math.Max(0, _used[idx] - delta);
    }

    private void ExitOperator(ulong operatorId)
    {
        lock (_lock)
        {
            _activeOperators.Remove(operatorId);
        }
    }

    /// <summary>An active operator registration on <see cref="SqlExecutionBudget"/>.</summary>
    public struct OperatorScope : IDisposable
    {
        private SqlExecutionBudget? _budget;
        private readonly ulong _id;

        internal OperatorScope(SqlExecutionBudget budget, ulong id)
        {
            _budget = budget;
            _id = id;
        }

        public void Dispose()
        {
            SqlExecutionBudget? budget = _budget;
            if (budget is not null)
            {
                _budget = null;
                budget.ExitOperator(_id);
            }
        }
    }
}

/// <summary>
/// Optional execution budget and disposable temporary store configuration supplied to <see cref="SelectCursor.Open"/>
/// (II-11 §§17–21). When omitted, <see cref="SelectCursor"/> keeps its default resident execution path.
/// </summary>
public sealed class SqlExecutionOptions
{
    /// <summary>Default on-demand resident memory budget (64 MiB) before operators spill to temporary storage (W-14 C-4).</summary>
    public const long DefaultOnDemandBudgetBytes = 64L * 1024L * 1024L;

    public SqlExecutionBudget? Budget { get; init; }

    public ISqlTempStore? TempStore { get; init; }

    /// <summary>
    /// When <see langword="false"/> (default), attaching a <see cref="Budget"/> or <see cref="TempStore"/> engages
    /// the legacy forced spill paths in <see cref="SelectCursor"/> (preserving all existing explicit spill tests).
    /// When <see langword="true"/>, small resident queries stay on the ACE-exact resident paths
    /// (<see cref="CalcDb.Sql.Planning.TieOrderPolicy.ExactAceQuicksortIfResident"/> /
    /// <see cref="CalcDb.Sql.Planning.RepresentativeSpellingPolicy.RecordedAceQuicksortRepresentative"/>)
    /// and spill ONLY on demand when estimated or reserved memory actually overflows <see cref="Budget"/> (W-14 C-4).
    /// </summary>
    public bool OnDemandSpillOnly { get; init; }

    /// <summary>
    /// Creates an on-demand spill configuration carrying a resident <see cref="SqlExecutionBudget"/> and an optional
    /// <see cref="LazySqlTempStore"/> (owned and disposed by the caller via <see cref="TempStore"/>) without flipping
    /// legacy forced <c>UseSpill</c> on small resident queries (W-14 C-4). Zero temporary files are created unless an
    /// operator actually overflows <paramref name="budgetBytes"/>.
    /// </summary>
    public static SqlExecutionOptions CreateOnDemand(
        long budgetBytes = DefaultOnDemandBudgetBytes,
        Func<ISqlTempStore>? lazyTempStoreFactory = null,
        long cleanupReserveBytes = 64 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(budgetBytes, 0L);
        return new SqlExecutionOptions
        {
            Budget = new SqlExecutionBudget(budgetBytes, cleanupReserveBytes),
            TempStore = lazyTempStoreFactory is not null ? new LazySqlTempStore(lazyTempStoreFactory) : null,
            OnDemandSpillOnly = true,
        };
    }

    /// <summary>Deterministic hash-seed injected into hash operators for simulation and collision control (II-11 §20).</summary>
    public ulong HashSeed { get; init; } = 0x9E3779B97F4A7C15UL;

    /// <summary>Payloads larger than this threshold spill to <see cref="TempChunkExtent"/> extents instead of staying inline.</summary>
    public int ChunkThresholdBytes { get; init; } = 4096;

    /// <summary>Maximum permitted temporary record frame length before rejecting as corrupt/oversized (T-SQL-54).</summary>
    public int MaxRecordFrameBytes { get; init; } = 16 * 1024 * 1024;

    /// <summary>Maximum number of live run descriptors admitted in a resident run directory before early merge/compaction.</summary>
    public int MaxDirectoryEntries { get; init; } = 64;

    /// <summary>Maximum staging buffer bytes used when writing or reading a spill run.</summary>
    public int MaxRunBufferBytes { get; init; } = 64 * 1024;

    /// <summary>Maximum number of concurrent input runs merged in one pass when budget permits.</summary>
    public int MaxMergeFanIn { get; init; } = 16;

    /// <summary>Maximum hash repartition depth before falling back to an ordered duplicate-run path on extreme skew (T-SQL-60).</summary>
    public int MaxHashRepartitionDepth { get; init; } = 4;

    /// <summary>Optional live plan execution tracker receiving runtime spill/hash continuation events and counters (II-11 §32, T-SQL-82).</summary>
    public CalcDb.Sql.Specialization.PlanExecutionTracker? PlanTracker { get; init; }

    /// <summary>Installed operator ID receiving sort spill/merge continuation events when <see cref="PlanTracker"/> is set.</summary>
    public int SortOperatorId { get; init; } = 1;

    /// <summary>Installed operator ID receiving hash/aggregate spill continuation events when <see cref="PlanTracker"/> is set.</summary>
    public int HashOperatorId { get; init; } = 1;

    /// <summary>Optional bounded LRU plan cache consulted by <see cref="SelectCursor.Open(BoundSelect, ISqlDatabase, ResultKind, IReadOnlyList{NativeVariant?}?, SqlExecutionOptions?, out SqlFailure?, bool, CancellationToken)"/> and <see cref="SelectCursor.ExplainPlan"/>.</summary>
    public CalcDb.Sql.Planning.PreparedPlanCache? PlanCache { get; init; }

    /// <summary>Workload family guiding <see cref="CalcDb.Sql.Planning.AccessPathSelector"/> cost calibration at cursor open (II-11 §35).</summary>
    public CalcDb.Sql.Specialization.WorkloadFamily WorkloadFamily { get; init; } = CalcDb.Sql.Specialization.WorkloadFamily.BulkSqlResidentOrSpilled;
}
