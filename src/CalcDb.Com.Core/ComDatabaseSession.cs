using System.Buffers;
using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Storage.Windows;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Spill;

namespace CalcDb.Com;

/// <summary>Classification of an external OS <c>.laccdb</c>/<c>.ldb</c> page/row lock conflict.</summary>
public enum ExternalPageLockConflict
{
    None,
    PageLocked,
    RowLocked,
}

/// <summary>Classification of an external OS <c>.laccdb</c>/<c>.ldb</c> table lock conflict.</summary>
public enum ExternalTableLockConflict
{
    None,
    Exclusive,
    InUse,
}

/// <summary>External OS table lock grants held on behalf of a single open recordset.</summary>
[Flags]
public enum ExternalTableHold
{
    None = 0,
    Read = 1,
    Intent = 2,
    DenyWrite = 4,
    DenyRead = 8,
}

/// <summary>
/// Native database session core shared by DAO and ADO:
/// owns the positioned file, optional lock file, page cache, format profile, decoded header, committed catalog snapshot,
/// extent tracking, cached TableDef/blob/query/relationship/collation/edit-context state, schema writer/reload,
/// <see cref="IPublicationTarget"/> writer-lease dispatch, and the closing commit protocol
/// (<see cref="TransactionCoordinator.NeedsCloseCommit"/> / <see cref="TransactionCoordinator.PublishCloseCommit"/>).
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "Session lifetime is closed explicitly by DisposeLockFile/DisposeAll across pooled DAO/ADO handles.")]
public sealed class ComDatabaseSession : IPublicationTarget
{
    private static long s_lockers;
    [ThreadStatic]
    private static LockerId? t_activeWriteLocker;

    /// <summary>A locker identity for a new DAO Workspace or ADO Connection: unique in the process (II-09; D-TXN-1).</summary>
    public static LockerId NextLocker() => new((ulong)Interlocked.Increment(ref s_lockers));

    internal static LockerId? SwapActiveWriteLocker(LockerId? next)
    {
        LockerId? previous = t_activeWriteLocker;
        t_activeWriteLocker = next;
        return previous;
    }

    internal static void RestoreActiveWriteLocker(LockerId? previous) => t_activeWriteLocker = previous;

    private readonly string _ownerLabel;
    private readonly Action<TableEditContext, CatalogEntry, TableDefinition>? _onEditContextCreated;
    private SessionFile? _file;
    private readonly string _fullPath;
    private readonly EncryptedDatabaseFile? _encryptedFile;
    private ICompanionLockFile? _lockFile;
    private ICompanionLockFile? _writerLockFile;
    private readonly Lock _nativeLockGate = new();
    private readonly Lock _externalRefreshGate = new();
    // Transient init mutex at 0x6000_0000 (tableDefPage=0, slot=0; never overlaps any real table's 0x6000+(tdef<<9)+s
    // dbDenyWrite lock since every user/system TableDef has page >= 2) serializes first-opener database lock-mode
    // negotiation over ACE 16's real II-09 §20 row-locking mode marker band 0x1000_0100 + (slot - 1)
    // (evidence/r-lock-mixed-engine/lock-mixed-slot-and-table-ranges-accdb-mdb 87ff383cba.a1, e1c4869c22.a1;
    // evidence/r-q103-ready-gate/lock-xproc-3proc-slots-and-ado-dao-interop-accdb-mdb 312b016bb8.a1 Scenario 2c).
    private const ulong DatabaseLockModeInitMutexOffset = 0x6000_0000;

    private static ulong RowLockOffset(ulong pageNumber, int rowSlot) =>
        CompanionLockOffsets.RowLockOffset(pageNumber, rowSlot);

    private static ulong RowTrackerKey(ulong pageNumber, int rowSlot) =>
        checked((pageNumber << 9) + (ulong)(uint)rowSlot);

    private INativeRangeAdapter? _nativeLocks;
    private NativeGrant? _databaseLockModeGrant;
    private bool _databaseLockModeConfigured;
    private bool _databaseRowLockModeActive;
    private readonly Dictionary<ulong, (int ReadRefCount, int IntentRefCount, NativeGrant? ReadGrant, NativeGrant? IntentGrant)> _tableOpenLocks = [];
    private readonly Dictionary<ulong, (int RefCount, NativeGrant Grant)> _tableDenyWriteLocks = [];
    private readonly Dictionary<ulong, (int RefCount, NativeGrant Grant)> _tableExclusiveLocks = [];
    private readonly Dictionary<ulong, (int RefCount, NativeGrant Grant)> _pageEditLocks = [];
    private readonly Dictionary<ulong, int> _rowLocksPerPage = [];
    private readonly Dictionary<(ulong Page, int Row), (int RefCount, NativeGrant Grant)> _rowEditLocks = [];
    private readonly HashSet<ulong> _externalConflictPages = [];
    private readonly HashSet<ulong> _refreshedExternalOsPages = [];
    private readonly Dictionary<int, int> _externalPreservedRowCounts = [];
    private ulong _nextNativeLockRequestId;
    private InProcessFileCoordinator? _fileCoordinator;
    private EngineKind? _attachedEngineKind;
    private ulong _extentPages;
    private string? _schemaFailure;
    private QueryCatalog? _queries;
    private string? _queriesFailure;
    private IReadOnlyList<Relationship>? _relationships;
    private IReadOnlyList<CheckConstraintCatalogEntry>? _checkConstraints;
    private CatalogRelationshipContext? _relationshipContext;
    private Dictionary<int, TableEditContext>? _editContexts;
    private List<MutationSemantics>? _retiredSemantics;
    private ExpressionRuleBinder? _ruleBinder;

    /// <summary>
    /// Session-scoped bounded LRU cache of compiled, immutable <see cref="ExpressionProgram"/> instances
    /// (Master Plan <c>Perf-7</c>), invalidated whenever catalog or table schema changes.
    /// </summary>
    public ExpressionProgramCache ExpressionPrograms { get; } = new();

    /// <summary>
    /// Session-scoped bounded LRU cache of compiled, immutable SQL query plans and templates
    /// (Master Plan <c>Perf-7</c>, W-14 Phase 4), invalidated whenever catalog or table schema changes.
    /// </summary>
    public PreparedPlanCache PlanCache { get; } = new();

    internal long? OnDemandSpillBudgetBytesForTest { get; set; }

    internal Func<ISqlTempStore>? SqlTempStoreFactoryForTest { get; set; }

    internal Action<SqlExecutionOptions>? OnExecutionOptionsCreatedForTest { get; set; }

    /// <summary>
    /// Creates an on-demand spill <see cref="SqlExecutionOptions"/> carrying a resident <see cref="SqlExecutionBudget"/>
    /// (default 64 MiB), a <see cref="LazySqlTempStore"/> backed by <see cref="TempFileSqlTempStore"/> (zero OS temp
    /// files created unless an operator actually overflows the budget), and optionally this session's
    /// <see cref="PlanCache"/> (Master Plan <c>Perf-6</c>/<c>Perf-7</c>, W-14 C-4). The caller owns
    /// <see cref="SqlExecutionOptions.TempStore"/> and MUST dispose it after closing the cursor and on open failure.
    /// </summary>
    public SqlExecutionOptions CreateOnDemandExecutionOptions(
        bool usePlanCache,
        long budgetBytes = SqlExecutionOptions.DefaultOnDemandBudgetBytes)
    {
        long effectiveBudget = OnDemandSpillBudgetBytesForTest ?? budgetBytes;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(effectiveBudget, 0L);
        Func<ISqlTempStore> factory = SqlTempStoreFactoryForTest ?? (static () => new TempFileSqlTempStore());
        SqlExecutionOptions options = new()
        {
            Budget = new SqlExecutionBudget(effectiveBudget),
            TempStore = new LazySqlTempStore(factory),
            OnDemandSpillOnly = true,
            PlanCache = usePlanCache ? PlanCache : null,
        };
        OnExecutionOptionsCreatedForTest?.Invoke(options);
        return options;
    }
    private CalcDb.Expressions.DatabaseCollation? _collation;
    private bool _collationMade;
    private static readonly string LocalMachineName = Environment.MachineName;
    private DateTime _lastObservedDiskWriteUtc;
    private byte[]? _lastObservedDiskPage0;
    private long _lastDiskRefreshTickMs;
    private ExternalPollThrottle? _externalPollThrottle;
    private long _externalOsPollCount;
    private long _externalOsWriteEpoch;
    private long _fullyRefreshedExternalOsEpoch;
    private long _firstPendingExternalOsTickMs;
    private DateTime _firstPendingExternalOsWriteUtc;
    private long _testExternalWriteAdvanceMs;
    private volatile string? _recoveryQuarantineReason;

    /// <summary>
    /// Immutable poll-throttle snapshot published atomically after an external-write poll returns <see langword="false"/>
    /// (v1.3.1 Perf-1 / C-6). Keeps <see cref="_lastDiskRefreshTickMs"/> strictly for actual refreshes while preventing
    /// repeated <c>GetFileInformationByHandle</c> + 4 KiB page-0 <c>ReadFile</c> OS syscalls after 5 s uptime and during
    /// <c>&lt; pageTimeoutMs</c> pending external-write windows. Storing <see cref="TimeoutMs"/> alongside
    /// <see cref="NextPollTickMs"/> guarantees lowering <c>dbPageTimeout</c> via <c>DBEngine.SetOption</c> never oversleeps.
    /// </summary>
    private sealed class ExternalPollThrottle(long nextPollTickMs, int timeoutMs)
    {
        public readonly long NextPollTickMs = nextPollTickMs;
        public readonly int TimeoutMs = timeoutMs;
    }

    /// <summary>Diagnostic counter incremented each time <see cref="IsPageTimeoutExpired"/> polls the OS file.</summary>
    internal long ExternalOsPollCount => Volatile.Read(ref _externalOsPollCount);

    internal void ResetExternalPollThrottle() => Volatile.Write(ref _externalPollThrottle, null);

    public ComDatabaseSession(
        SessionFile file,
        ICompanionLockFile? lockFile,
        PageCache cache,
        FileProfile profile,
        DatabaseHeader header,
        ulong pageCount,
        CatalogSnapshot catalog,
        bool readOnly,
        string ownerLabel,
        Action<TableEditContext, CatalogEntry, TableDefinition>? onEditContextCreated = null,
        bool exclusive = false,
        EncryptedDatabaseFile? encryptedFile = null)
    {
        _file = file;
        _fullPath = file.FullPath;
        _encryptedFile = encryptedFile;
        _lockFile = lockFile;
        if (lockFile is not null)
        {
            _nativeLocks = lockFile.CreateRangeAdapter("session", disposeLockFileWithAdapter: false);
        }
        Cache = cache;
        ExtentPolicy = file.ExtentPolicy ?? new FileExtentPolicy(LargeFileMode.LargeFileMaxExtentBytes);
        Profile = profile;
        Header = header;
        _extentPages = pageCount;
        Catalog = catalog;
        LargeFileAdmission = EvaluateLargeFileAdmission(cache, profile.Descriptor, catalog, pageCount);
        SyncExtentPolicyFromAdmission(LargeFileAdmission, profile.Descriptor);
        ReadOnly = readOnly;
        ReadOnlyAtOpen = readOnly;
        Exclusive = exclusive;
        _ownerLabel = ownerLabel;
        _onEditContextCreated = onEditContextCreated;
        _lastObservedDiskWriteUtc = file.LastLocalWriteUtc;
        if (_lastObservedDiskWriteUtc == default && file.FullPath.Length > 0)
        {
            if (file.TryGetExtentAndLastWriteUtc(out _, out DateTime initWriteUtc))
            {
                _lastObservedDiskWriteUtc = initWriteUtc;
            }
            else
            {
                try
                {
                    _lastObservedDiskWriteUtc = File.GetLastWriteTimeUtc(file.FullPath);
                }
                catch (IOException)
                {
                }
            }
        }
        if (!exclusive && file.FullPath.Length > 0 && profile.Descriptor.PageSize > 0)
        {
            byte[] initialPage0 = new byte[profile.Descriptor.PageSize];
            if (TryReadDiskPage0(file, initialPage0))
            {
                _lastObservedDiskPage0 = initialPage0;
            }
        }
        _lastDiskRefreshTickMs = Environment.TickCount64;
    }

    /// <summary>
    /// True when at least <paramref name="pageTimeoutMs"/> milliseconds have elapsed since this shared session
    /// opened or last refreshed from disk AND a pending external write (in-process peer or cross-process OS write)
    /// is itself at least <paramref name="pageTimeoutMs"/> milliseconds old (ACE default <c>dbPageTimeout</c> = 5000 ms;
    /// <c>evidence/r-fix-cat-txn/cat-xproc-catalog-visibility</c> 8a01a7b908.a1 call 19;
    /// <c>evidence/r-lock-3-4-txn/read-schema-held-descriptors</c> f506c177f9.a1 calls 64, 74).
    /// </summary>
    public bool IsPageTimeoutExpired(int pageTimeoutMs)
    {
        if (Exclusive || pageTimeoutMs <= 0)
        {
            return false;
        }
        long nowTick = Environment.TickCount64;
        if (nowTick - Volatile.Read(ref _lastDiskRefreshTickMs) < pageTimeoutMs)
        {
            return false;
        }
        // Fast path (Perf-1 / C-6): 0 OS syscalls, 0 locks while within the throttle window for this or a smaller timeout.
        ExternalPollThrottle? throttle = Volatile.Read(ref _externalPollThrottle);
        if (throttle is not null && pageTimeoutMs >= throttle.TimeoutMs && nowTick < throttle.NextPollTickMs)
        {
            return false;
        }
        long maxObservedAgeMs = -1;
        if (_fileCoordinator is { } coord && coord.TryGetPendingExternalWriteTickMs(this, out long inProcWriteTick))
        {
            long inProcAgeMs = Math.Max(0L, nowTick - inProcWriteTick);
            if (inProcAgeMs >= pageTimeoutMs)
            {
                return true;
            }
            maxObservedAgeMs = inProcAgeMs;
        }
        if (_file is { } file)
        {
            ulong diskExtent = Math.Max(_extentPages, _fileCoordinator?.DiskExtentPages ?? 0UL);
            Interlocked.Increment(ref _externalOsPollCount);
            DetectExternalOsWrite(file, ref diskExtent);
            if (TrySnapshotPendingExternalRefreshEpoch(out _))
            {
                long testAdvanceMs = Volatile.Read(ref _testExternalWriteAdvanceMs);
                DateTime diskWriteUtc = default;
                try
                {
                    if (file.FullPath.Length > 0)
                    {
                        diskWriteUtc = File.GetLastWriteTimeUtc(file.FullPath);
                    }
                }
                catch (IOException)
                {
                }
                long firstDetectedTick;
                DateTime firstExternalWriteUtc;
                lock (_externalRefreshGate)
                {
                    firstDetectedTick = _firstPendingExternalOsTickMs;
                    firstExternalWriteUtc = _firstPendingExternalOsWriteUtc;
                }
                DateTime effectiveWriteUtc = firstExternalWriteUtc != default && (diskWriteUtc == default || firstExternalWriteUtc < diskWriteUtc)
                    ? firstExternalWriteUtc
                    : diskWriteUtc;
                if (effectiveWriteUtc != default)
                {
                    double osAgeMs = (DateTime.UtcNow - effectiveWriteUtc).TotalMilliseconds + testAdvanceMs;
                    if (osAgeMs >= pageTimeoutMs)
                    {
                        return true;
                    }
                    long clampedOsAge = osAgeMs <= 0 ? 0L : (long)Math.Ceiling(osAgeMs);
                    if (clampedOsAge > maxObservedAgeMs)
                    {
                        maxObservedAgeMs = clampedOsAge;
                    }
                }
                if (firstDetectedTick != 0)
                {
                    long tickAgeMs = Math.Max(0L, nowTick - firstDetectedTick + testAdvanceMs);
                    if (tickAgeMs >= pageTimeoutMs)
                    {
                        return true;
                    }
                    if (tickAgeMs > maxObservedAgeMs)
                    {
                        maxObservedAgeMs = tickAgeMs;
                    }
                }
            }
        }
        // Clean check: any external write arriving after nowTick cannot reach age pageTimeoutMs before nowTick + pageTimeoutMs.
        // Pending write window: skip redundant OS syscalls until the oldest observed pending write reaches age pageTimeoutMs.
        long remainingMs = maxObservedAgeMs >= 0
            ? Math.Max(1L, pageTimeoutMs - maxObservedAgeMs)
            : pageTimeoutMs;
        Volatile.Write(ref _externalPollThrottle, new ExternalPollThrottle(nowTick + remainingMs, pageTimeoutMs));
        return false;
    }

    /// <summary>
    /// Move the last-disk-refresh timestamp (and any already-pending external write timestamp) backwards by
    /// <paramref name="elapsedMs"/> so unit tests can exercise <see cref="IsPageTimeoutExpired"/> without sleeping
    /// 5+ wall-clock seconds. When no external write is pending yet, only the session clock advances (simulating
    /// idle time elapsed before a peer writes).
    /// </summary>
    internal void AdvanceDiskRefreshClockForTest(long elapsedMs)
    {
        Interlocked.Add(ref _lastDiskRefreshTickMs, -elapsedMs);
        ResetExternalPollThrottle();
        _fileCoordinator?.AdvancePendingExternalWriteClockForTest(this, elapsedMs);
        if (!Exclusive && _file is { } file)
        {
            ulong diskExtent = Math.Max(_extentPages, _fileCoordinator?.DiskExtentPages ?? 0UL);
            DetectExternalOsWrite(file, ref diskExtent);
            if (TrySnapshotPendingExternalRefreshEpoch(out _))
            {
                Interlocked.Add(ref _testExternalWriteAdvanceMs, elapsedMs);
            }
        }
    }

    /// <summary>True when this shared session holds a live companion <c>.laccdb</c>/<c>.ldb</c> lock file.</summary>
    public bool HasExternalLockFile => !Exclusive && _lockFile is not null && _nativeLocks is not null;

    /// <summary>Probe whether companion lock slot <paramref name="slot"/> is actively held by a CalcDb session (<c>0x6000_0100 + slot</c>, A-04 §4.3).</summary>
    public bool IsSlotHeldByCalcDb(int slot) => _lockFile is { } lf && lf.IsSlotHeldByCalcDb(slot);

    /// <summary>
    /// Establish or join the database-wide page-level vs row-level locking mode sentinel on the companion
    /// <c>.laccdb</c>/<c>.ldb</c> lock file: the first shared opener wins until the last opener closes
    /// (<c>evidence/r-q103-ready-gate/lock-xproc-3proc-slots-and-ado-dao-interop-accdb-mdb</c> <c>312b016bb8.a1</c>
    /// Scenario 2c: DAO opens first so ADO default <c>Execute UPDATE</c> reports peer user/machine;
    /// <c>evidence/r-q2-ado-misc/results-timeout-lock-wait</c> <c>2e260b57a7.a1</c> and
    /// <c>evidence/r-oledb-odbc/txn-two-process</c> <c>5e012e129f.a1</c>: ADO default opens first so
    /// <c>Execute UPDATE</c> reports bare <c>Could not update; currently locked.</c>).
    /// </summary>
    public void ConfigureDatabaseLockMode(bool preferRowLevel)
    {
        if (Exclusive)
        {
            return;
        }
        lock (_nativeLockGate)
        {
            if (_lockFile is null || _nativeLocks is null || _databaseLockModeConfigured)
            {
                return;
            }
            ICompanionLockFile lf = _lockFile;
            INativeRangeAdapter adapter = _nativeLocks;
            int ownIndex = lf.Slot - 1;

            NativeGrant? initMutex = AcquireDatabaseLockModeInitMutex(adapter);
            try
            {
                bool otherHoldsRowMarker = !TryProbeBandExcludingSlot(
                    adapter,
                    CompanionLockOffsets.RowLockModeMarkerBase,
                    CompanionLockOffsets.MaxSlots,
                    ownIndex);
                bool effectiveRowLevel;
                if (otherHoldsRowMarker)
                {
                    effectiveRowLevel = true;
                }
                else
                {
                    bool otherHoldsSlot = !TryProbeBandExcludingSlot(
                        adapter,
                        CompanionLockOffsets.SlotLockBase + 1UL,
                        CompanionLockOffsets.MaxSlots,
                        ownIndex);
                    effectiveRowLevel = otherHoldsSlot ? false : preferRowLevel;
                }

                if (effectiveRowLevel)
                {
                    ulong markerOffset = CompanionLockOffsets.RowLockModeMarkerOffset(lf.Slot);
                    NativeRangeAcquireResult markerRes = adapter.Acquire(CreateLockFileRequest(markerOffset, 1UL, NativeLockMode.Exclusive));
                    if (markerRes.Granted && markerRes.Grant is not null)
                    {
                        _databaseLockModeGrant = markerRes.Grant;
                    }
                }
                _databaseRowLockModeActive = effectiveRowLevel;
                _databaseLockModeConfigured = true;
            }
            finally
            {
                if (initMutex is not null)
                {
                    adapter.Release(initMutex);
                }
            }
        }
    }

    /// <summary>
    /// Whether the database's active shared locking mode is row-level (established when an ADO row-level opener
    /// created/joined the <c>.laccdb</c>/<c>.ldb</c> before any page-level opener).
    /// </summary>
    public bool IsDatabaseRowLockModeActive()
    {
        if (Exclusive)
        {
            return false;
        }
        lock (_nativeLockGate)
        {
            if (_databaseLockModeConfigured)
            {
                return _databaseRowLockModeActive;
            }
            if (_databaseRowLockModeActive)
            {
                return true;
            }
            if (_lockFile is null || _nativeLocks is null)
            {
                return false;
            }
            ICompanionLockFile lf = _lockFile;
            INativeRangeAdapter adapter = _nativeLocks;
            NativeGrant? initMutex = AcquireDatabaseLockModeInitMutex(adapter);
            try
            {
                return !TryProbeBandExcludingSlot(
                    adapter,
                    CompanionLockOffsets.RowLockModeMarkerBase,
                    CompanionLockOffsets.MaxSlots,
                    lf.Slot - 1);
            }
            finally
            {
                if (initMutex is not null)
                {
                    adapter.Release(initMutex);
                }
            }
        }
    }

    /// <summary>
    /// True when another open <see cref="ComDatabaseSession"/> in this process currently holds the OS page lock on
    /// <paramref name="pageNumber"/> (optionally filtered to <paramref name="requiredHolderKind"/>), distinguishing
    /// in-process contention from cross-process OS locks.
    /// </summary>
    public bool IsExternalPageLockHeldInProcessByOther(ulong pageNumber, EngineKind? requiredHolderKind = null) =>
        !Exclusive && _fullPath.Length > 0
        && SameThreadOsLockTracker.IsHeldByOtherInProcess(this, _fullPath, OsLockKind.PageExclusive, pageNumber, requiredHolderKind);

    /// <summary>Read the user and machine name of another active session in the companion lock file.</summary>
    public bool TryReadExternalLockHolder(out string user, out string machine)
    {
        if (_lockFile is { } lf && lf.TryReadOtherActiveHolder(out string? u, out string? m) && u is not null && m is not null)
        {
            user = u;
            machine = m;
            return true;
        }
        user = "admin";
        machine = LocalMachineName;
        return false;
    }

    /// <summary>
    /// Acquire ref-counted per-slot OS table-open locks (<c>0x4000_0000</c> and <c>0x5000_0000</c> bands;
    /// <c>evidence/w-10-readers-only/lock-ranges-shared-readonly</c> <c>34110f93a8.a1</c> event 15) on <paramref name="tableDefPage"/>.
    /// </summary>
    public bool AcquireExternalTableOpenLock(ulong tableDefPage) =>
        TryAcquireExternalTableOpenLock(tableDefPage, out _, out _);

    /// <summary>Release one ref-count of the OS table-open locks on <paramref name="tableDefPage"/>.</summary>
    public void ReleaseExternalTableOpenLock(ulong tableDefPage) =>
        ReleaseExternalTableOpenLock(tableDefPage, releaseRead: true, releaseIntent: true);

    /// <summary>Release specific ref-counted OS table-open lock components on <paramref name="tableDefPage"/>.</summary>
    public void ReleaseExternalTableOpenLock(ulong tableDefPage, bool releaseRead, bool releaseIntent)
    {
        if (tableDefPage == 0 || (!releaseRead && !releaseIntent))
        {
            return;
        }
        lock (_nativeLockGate)
        {
            if (!_tableOpenLocks.TryGetValue(tableDefPage, out var existing))
            {
                return;
            }
            int nextRead = releaseRead ? Math.Max(0, existing.ReadRefCount - 1) : existing.ReadRefCount;
            int nextIntent = releaseIntent ? Math.Max(0, existing.IntentRefCount - 1) : existing.IntentRefCount;
            NativeGrant? readGrant = existing.ReadGrant;
            NativeGrant? intentGrant = existing.IntentGrant;
            if (nextRead == 0 && readGrant is not null)
            {
                _nativeLocks?.Release(readGrant);
                readGrant = null;
            }
            if (nextIntent == 0 && intentGrant is not null)
            {
                _nativeLocks?.Release(intentGrant);
                intentGrant = null;
                if (_fullPath.Length > 0)
                {
                    SameThreadOsLockTracker.Unregister(this, _fullPath, OsLockKind.TableOpenIntent, tableDefPage);
                }
            }
            if (nextRead == 0 && nextIntent == 0)
            {
                _tableOpenLocks.Remove(tableDefPage);
                if (_fullPath.Length > 0)
                {
                    SameThreadOsLockTracker.Unregister(this, _fullPath, OsLockKind.TableOpen, tableDefPage);
                }
            }
            else
            {
                _tableOpenLocks[tableDefPage] = (nextRead, nextIntent, readGrant, intentGrant);
            }
        }
    }

    /// <summary>
    /// Acquire a ref-counted external OS <c>dbDenyWrite</c> lock across all slots of the write-intent band
    /// (<c>0x5000_0000</c>) plus this session's read slot (<c>0x4000_0000</c>) on <paramref name="tableDefPage"/>
    /// (<c>evidence/r-q100-ready-gate/lock-xproc-pessimistic-page-vs-row-and-timeout-accdb-mdb</c> <c>9e1e971ea2.a1</c>
    /// calls a:74, a:92, b:66..80, a:194, b:203..217; <c>evidence/r-lock-3-4-txn/write-deny-options</c> <c>01b104a62c.a1</c>).
    /// Blocks peer table-type opens, <c>UPDATE</c>, and second <c>dbDenyWrite</c> with DAO <c>3262</c>, while allowing
    /// snapshots, <c>dbReadOnly</c> dynasets, and read-only-downgraded rw dynasets (<c>Edit</c> fails <c>3027</c>).
    /// </summary>
    public bool TryAcquireExternalTableDenyWriteLock(
        ulong tableDefPage,
        LockWaitPolicy waitPolicy,
        out ExternalTableLockConflict conflict,
        out string holderUser,
        out string holderMachine)
    {
        conflict = ExternalTableLockConflict.None;
        holderUser = "admin";
        holderMachine = LocalMachineName;
        if (Exclusive || ReadOnly || tableDefPage == 0)
        {
            return true;
        }
        if (!TryAcquireExternalTableOpenLock(tableDefPage, waitPolicy, readOnly: true, isTableType: false, out _, out conflict, out holderUser, out holderMachine))
        {
            return false;
        }
        ICompanionLockFile? lf;
        INativeRangeAdapter? adapter;
        string fullPath;
        lock (_nativeLockGate)
        {
            if (_lockFile is null || _nativeLocks is null)
            {
                ReleaseExternalTableOpenLock(tableDefPage, releaseRead: true, releaseIntent: false);
                conflict = ExternalTableLockConflict.InUse;
                return false;
            }
            if (_tableDenyWriteLocks.TryGetValue(tableDefPage, out var existing))
            {
                _tableDenyWriteLocks[tableDefPage] = (existing.RefCount + 1, existing.Grant);
                if (_tableOpenLocks.TryGetValue(tableDefPage, out var openExisting))
                {
                    _tableOpenLocks[tableDefPage] = (openExisting.ReadRefCount, openExisting.IntentRefCount + 1, openExisting.ReadGrant, openExisting.IntentGrant);
                }
                return true;
            }
            lf = _lockFile;
            adapter = _nativeLocks;
            fullPath = _fullPath;
        }

        // II-09 §20 (evidence/r-lock-mixed-engine/lock-mixed-slot-and-table-ranges-accdb-mdb 87ff383cba.a1,
        // e1c4869c22.a1): ACE 16 dbDenyWrite locks this session's own per-slot byte in 0x6000+(tdef<<9)+s
        // alongside 0x4000+(tdef<<9)+s and 0x5000+(tdef<<9)+s. Dekker race-free order: acquire 0x6000+s FIRST,
        // then verify no OTHER slot holds 0x6000 (another dbDenyWrite) or 0x5000 (peer writable open/DML).
        ulong denyOffset = CompanionLockOffsets.TableDenyWriteLockOffset(tableDefPage, lf.Slot);
        ulong denyBandStart = CompanionLockOffsets.TableDenyWriteExclusiveRangeOffset(tableDefPage);
        ulong intentBandStart = CompanionLockOffsets.TableWriteIntentExclusiveRangeOffset(tableDefPage);
        ulong intentOffset = CompanionLockOffsets.TableWriteIntentLockOffset(tableDefPage, lf.Slot);
        int ownIndex = lf.Slot - 1;
        int retries = Math.Max(0, waitPolicy.Retries);
        int delayMs = Math.Max(0, (int)waitPolicy.Delay.TotalMilliseconds);
        for (int attempt = 0; ; attempt++)
        {
            NativeRangeAcquireResult denyRes = adapter.Acquire(CreateLockFileRequest(denyOffset, 1UL, NativeLockMode.Exclusive));
            if (denyRes.Granted && denyRes.Grant is not null)
            {
                bool peersClear = TryProbeBandExcludingSlot(adapter, denyBandStart, CompanionLockOffsets.MaxSlots, ownIndex)
                    && TryProbeBandExcludingSlot(adapter, intentBandStart, CompanionLockOffsets.MaxSlots, ownIndex);
                if (peersClear)
                {
                    lock (_nativeLockGate)
                    {
                        if (_lockFile is null || _nativeLocks is null)
                        {
                            adapter.Release(denyRes.Grant);
                            conflict = ExternalTableLockConflict.InUse;
                            return false;
                        }
                        if (_tableDenyWriteLocks.TryGetValue(tableDefPage, out var raced))
                        {
                            adapter.Release(denyRes.Grant);
                            _tableDenyWriteLocks[tableDefPage] = (raced.RefCount + 1, raced.Grant);
                        }
                        else
                        {
                            _tableDenyWriteLocks[tableDefPage] = (1, denyRes.Grant);
                            if (fullPath.Length > 0)
                            {
                                SameThreadOsLockTracker.Register(this, fullPath, OsLockKind.TableDenyWrite, tableDefPage);
                            }
                        }
                        // Also hold our own per-slot 0x5000 write-intent byte to match ACE 16's three-band hold.
                        if (_tableOpenLocks.TryGetValue(tableDefPage, out var openEntry))
                        {
                            NativeGrant? intentGrant = openEntry.IntentGrant;
                            if (intentGrant is null)
                            {
                                NativeRangeAcquireResult ownIntentRes = adapter.Acquire(CreateLockFileRequest(intentOffset, 1UL, NativeLockMode.Exclusive));
                                if (ownIntentRes.Granted && ownIntentRes.Grant is not null)
                                {
                                    intentGrant = ownIntentRes.Grant;
                                    if (fullPath.Length > 0)
                                    {
                                        SameThreadOsLockTracker.Register(this, fullPath, OsLockKind.TableOpenIntent, tableDefPage);
                                    }
                                }
                            }
                            _tableOpenLocks[tableDefPage] = (openEntry.ReadRefCount, openEntry.IntentRefCount + 1, openEntry.ReadGrant, intentGrant);
                        }
                    }
                    return true;
                }
                adapter.Release(denyRes.Grant);
            }
            if (attempt >= retries
                || (fullPath.Length > 0
                    && (SameThreadOsLockTracker.IsHeldByOtherOnCurrentThread(this, fullPath, OsLockKind.TableDenyWrite, tableDefPage)
                        || SameThreadOsLockTracker.IsHeldByOtherOnCurrentThread(this, fullPath, OsLockKind.TableOpenIntent, tableDefPage))))
            {
                ReleaseExternalTableOpenLock(tableDefPage, releaseRead: true, releaseIntent: false);
                conflict = ExternalTableLockConflict.InUse;
                if (lf.TryFindTableLockHolder(tableDefPage, out string? u, out string? m) && u is not null && m is not null)
                {
                    holderUser = u;
                    holderMachine = m;
                }
                else
                {
                    TryReadExternalLockHolder(out holderUser, out holderMachine);
                }
                return false;
            }
            if (delayMs > 0)
            {
                Thread.Sleep(delayMs);
            }
        }
    }

    /// <summary>Release one ref-count of a <c>dbDenyWrite</c> lock acquired by <see cref="TryAcquireExternalTableDenyWriteLock"/>.</summary>
    public void ReleaseExternalTableDenyWriteLock(ulong tableDefPage)
    {
        if (tableDefPage == 0)
        {
            return;
        }
        bool releaseIntent = false;
        lock (_nativeLockGate)
        {
            if (_tableDenyWriteLocks.TryGetValue(tableDefPage, out var existing))
            {
                releaseIntent = true;
                if (existing.RefCount > 1)
                {
                    _tableDenyWriteLocks[tableDefPage] = (existing.RefCount - 1, existing.Grant);
                }
                else
                {
                    _tableDenyWriteLocks.Remove(tableDefPage);
                    if (_fullPath.Length > 0)
                    {
                        SameThreadOsLockTracker.Unregister(this, _fullPath, OsLockKind.TableDenyWrite, tableDefPage);
                    }
                    _nativeLocks?.Release(existing.Grant);
                }
            }
        }
        ReleaseExternalTableOpenLock(tableDefPage, releaseRead: true, releaseIntent: releaseIntent);
    }

    /// <summary>
    /// Acquire a ref-counted exclusive OS table lock across all slots of <paramref name="tableDefPage"/> for DDL
    /// (<c>evidence/r-q96-ready-gate/lock-multiprocess-laccdb-conflicts-and-timeouts-accdb-mdb</c> <c>95ab69ba01.a1</c>
    /// calls b:34, b:104; <c>evidence/r-lock-3-4-txn/write-ddl-vs-open-transaction</c> <c>bc9e5dc345.a1</c> calls
    /// b:6, b:11, b:16: fails DAO <c>3262</c> with peer user &amp; machine when another session holds the table open
    /// or holds uncommitted DML on it). Re-entrant on the same session so multiple DDL statements inside one
    /// transaction can hold the lock until transaction resolution.
    /// </summary>
    public bool TryAcquireExternalTableExclusiveLock(
        ulong tableDefPage,
        LockWaitPolicy waitPolicy,
        out bool acquiredLock,
        out string holderUser,
        out string holderMachine)
    {
        acquiredLock = false;
        holderUser = "admin";
        holderMachine = LocalMachineName;
        if (Exclusive || ReadOnly || tableDefPage == 0)
        {
            return true;
        }
        ICompanionLockFile? lf;
        INativeRangeAdapter? adapter;
        string fullPath;
        lock (_nativeLockGate)
        {
            if (_lockFile is null || _nativeLocks is null)
            {
                return false;
            }
            if (_tableExclusiveLocks.TryGetValue(tableDefPage, out var existing))
            {
                _tableExclusiveLocks[tableDefPage] = (existing.RefCount + 1, existing.Grant);
                acquiredLock = true;
                return true;
            }
            lf = _lockFile;
            adapter = _nativeLocks;
            fullPath = _fullPath;
        }
        ulong offset = CompanionLockOffsets.TableExclusiveRangeOffset(tableDefPage);
        int retries = Math.Max(0, waitPolicy.Retries);
        int delayMs = Math.Max(0, (int)waitPolicy.Delay.TotalMilliseconds);
        for (int attempt = 0; ; attempt++)
        {
            NativeRangeAcquireResult res = adapter.Acquire(CreateLockFileRequest(offset, CompanionLockOffsets.TableExclusiveRangeLength, NativeLockMode.Exclusive));
            if (res.Granted && res.Grant is not null)
            {
                lock (_nativeLockGate)
                {
                    if (_lockFile is null || _nativeLocks is null)
                    {
                        adapter.Release(res.Grant);
                        return false;
                    }
                    if (_tableExclusiveLocks.TryGetValue(tableDefPage, out var raced))
                    {
                        adapter.Release(res.Grant);
                        _tableExclusiveLocks[tableDefPage] = (raced.RefCount + 1, raced.Grant);
                    }
                    else
                    {
                        _tableExclusiveLocks[tableDefPage] = (1, res.Grant);
                        if (fullPath.Length > 0)
                        {
                            SameThreadOsLockTracker.Register(this, fullPath, OsLockKind.TableExclusive, tableDefPage);
                        }
                    }
                }
                acquiredLock = true;
                return true;
            }
            if (attempt >= retries
                || (fullPath.Length > 0
                    && (SameThreadOsLockTracker.IsHeldByOtherOnCurrentThread(this, fullPath, OsLockKind.TableOpen, tableDefPage)
                        || SameThreadOsLockTracker.IsHeldByOtherOnCurrentThread(this, fullPath, OsLockKind.TableExclusive, tableDefPage))))
            {
                if (lf.TryFindTableLockHolder(tableDefPage, out string? u, out string? m) && u is not null && m is not null)
                {
                    holderUser = u;
                    holderMachine = m;
                }
                else
                {
                    TryReadExternalLockHolder(out holderUser, out holderMachine);
                }
                return false;
            }
            if (delayMs > 0)
            {
                Thread.Sleep(delayMs);
            }
        }
    }

    /// <summary>Release one ref-count of an exclusive OS DDL table lock previously acquired by <see cref="TryAcquireExternalTableExclusiveLock"/>.</summary>
    public void ReleaseExternalTableExclusiveLock(ulong tableDefPage)
    {
        if (tableDefPage == 0)
        {
            return;
        }
        lock (_nativeLockGate)
        {
            if (!_tableExclusiveLocks.TryGetValue(tableDefPage, out var existing))
            {
                return;
            }
            if (existing.RefCount > 1)
            {
                _tableExclusiveLocks[tableDefPage] = (existing.RefCount - 1, existing.Grant);
                return;
            }
            _tableExclusiveLocks.Remove(tableDefPage);
            if (_fullPath.Length > 0)
            {
                SameThreadOsLockTracker.Unregister(this, _fullPath, OsLockKind.TableExclusive, tableDefPage);
            }
            if (_nativeLocks is { } adapter)
            {
                adapter.Release(existing.Grant);
                if (_lockFile is { } lf
                    && _tableOpenLocks.TryGetValue(tableDefPage, out var deferredOpen)
                    && deferredOpen.ReadRefCount > 0
                    && deferredOpen.ReadGrant is null)
                {
                    ulong readOffset = CompanionLockOffsets.TableReadLockOffset(tableDefPage, lf.Slot);
                    NativeRangeAcquireResult readRes = adapter.Acquire(CreateLockFileRequest(readOffset, 1UL, NativeLockMode.Exclusive));
                    if (readRes.Granted && readRes.Grant is not null)
                    {
                        _tableOpenLocks[tableDefPage] = (deferredOpen.ReadRefCount, deferredOpen.IntentRefCount, readRes.Grant, deferredOpen.IntentGrant);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Acquire a ref-counted live OS byte-range write/edit lock on <paramref name="pageNumber"/> in the companion
    /// <c>.laccdb</c>/<c>.ldb</c> file (<c>evidence/r-q96-ready-gate/lock-multiprocess-laccdb-conflicts-and-timeouts-accdb-mdb</c>
    /// <c>95ab69ba01.a1</c> calls b:14, b:20, b:84, b:90: conflict fails DAO <c>3260</c> with peer user &amp; machine).
    /// </summary>
    public bool TryAcquireExternalPageLock(
        ulong pageNumber,
        LockWaitPolicy waitPolicy,
        out string holderUser,
        out string holderMachine) =>
        TryAcquireExternalPageLock(pageNumber, waitPolicy, out holderUser, out holderMachine, out _);

    /// <summary>
    /// Acquire a ref-counted live OS exclusive page lock on <paramref name="pageNumber"/> and distinguish a peer
    /// exclusive page lock (<see cref="ExternalPageLockConflict.PageLocked"/>, DAO <c>3260</c>) from a peer shared
    /// row-level page lock (<see cref="ExternalPageLockConflict.RowLocked"/>, DAO <c>3218</c>;
    /// <c>evidence/r-lock-3-4-txn/write-timing-ado-lock-mode-page</c>, <c>write-timing-ado-lock-mode-row</c>,
    /// <c>evidence/r-q100-ready-gate/lock-xproc-pessimistic-page-vs-row-and-timeout-accdb-mdb</c>).
    /// </summary>
    public bool TryAcquireExternalPageLock(
        ulong pageNumber,
        LockWaitPolicy waitPolicy,
        out string holderUser,
        out string holderMachine,
        out ExternalPageLockConflict conflict)
    {
        conflict = ExternalPageLockConflict.None;
        holderUser = "admin";
        holderMachine = LocalMachineName;
        if (Exclusive || ReadOnly)
        {
            return true;
        }
        ICompanionLockFile? lf;
        INativeRangeAdapter? adapter;
        string fullPath;
        lock (_nativeLockGate)
        {
            if (_lockFile is null || _nativeLocks is null)
            {
                // BUG-PEER-LOCK-ADMISSION (W-11/W-12/W-L5/W-L6): a writable shared session without a companion
                // lock file / native range adapter must NEVER silently report external page-lock acquisition success.
                conflict = ExternalPageLockConflict.PageLocked;
                return false;
            }
            if (_pageEditLocks.TryGetValue(pageNumber, out var existing))
            {
                _pageEditLocks[pageNumber] = (existing.RefCount + 1, existing.Grant);
                return true;
            }
            lf = _lockFile;
            adapter = _nativeLocks;
            fullPath = _fullPath;
        }

        ulong offset = CompanionLockOffsets.PageLockOffset(pageNumber);
        int retries = Math.Max(0, waitPolicy.Retries);
        int delayMs = Math.Max(0, (int)waitPolicy.Delay.TotalMilliseconds);
        for (int attempt = 0; ; attempt++)
        {
            // II-09 §20 (evidence/r-lock-mixed-engine/lock-mixed-slot-and-table-ranges-accdb-mdb 87ff383cba.a1,
            // e1c4869c22.a1): page-mode edit/BeginTrans UPDATE lock is 0x2000_0000 + (p << 9) + 1, length 257,
            // naturally colliding with every row lock (0x2000_0000 + (p << 9) + 1 + r, len 1, r in 0..255) and
            // with real ACE 16 page locks (len 257 for slot 1 / 258 for slot 2).
            NativeRangeAcquireResult res = adapter.Acquire(CreateLockFileRequest(offset, CompanionLockOffsets.PageLockLength, NativeLockMode.Exclusive));
            if (res.Granted && res.Grant is not null)
            {
                lock (_nativeLockGate)
                {
                    if (_lockFile is null || _nativeLocks is null)
                    {
                        adapter.Release(res.Grant);
                        conflict = ExternalPageLockConflict.PageLocked;
                        return false;
                    }
                    if (_pageEditLocks.TryGetValue(pageNumber, out var raced))
                    {
                        adapter.Release(res.Grant);
                        _pageEditLocks[pageNumber] = (raced.RefCount + 1, raced.Grant);
                    }
                    else
                    {
                        _pageEditLocks[pageNumber] = (1, res.Grant);
                        if (fullPath.Length > 0)
                        {
                            SameThreadOsLockTracker.Register(this, fullPath, OsLockKind.PageExclusive, pageNumber);
                        }
                    }
                }
                return true;
            }
            if (attempt >= retries
                || (fullPath.Length > 0
                    && (SameThreadOsLockTracker.IsHeldByOtherOnCurrentThread(this, fullPath, OsLockKind.PageExclusive, pageNumber)
                        || SameThreadOsLockTracker.IsHeldByOtherOnCurrentThread(this, fullPath, OsLockKind.PageShared, pageNumber))))
            {
                // The 257th byte (+0x101) is locked by every page lock (CalcDb and ACE 16) and never by any
                // row lock (rows occupy +0x01..+0x100). If the sentinel byte is free, the conflict is a peer row lock.
                ulong sentinelOffset = CompanionLockOffsets.PageLockSentinelOffset(pageNumber);
                NativeRangeAcquireResult sentinelProbe = adapter.Acquire(CreateLockFileRequest(sentinelOffset, 1UL, NativeLockMode.Exclusive));
                if (sentinelProbe.Granted && sentinelProbe.Grant is not null)
                {
                    adapter.Release(sentinelProbe.Grant);
                    conflict = ExternalPageLockConflict.RowLocked;
                }
                else
                {
                    conflict = ExternalPageLockConflict.PageLocked;
                }
                EngineKind? inProcessExcludedKind = _attachedEngineKind == EngineKind.Ado ? null : EngineKind.Ado;
                if (!IsExternalPageLockHeldInProcessByOther(pageNumber, inProcessExcludedKind))
                {
                    // evidence/r-lock-3-4-txn/txn-local-xproc-same-page (ff443b90ec.a1 calls b:18, b:40, b:118),
                    // evidence/r-lock-3-4-txn/txn-local-xproc-same-row (c23d2fb770.a1 calls b:18, b:40):
                    // hitting an external OS 3260 page-lock conflict invalidates that conflicted page on the next read
                    // even within dbPageTimeout without disturbing unrelated cached tables.
                    lock (_nativeLockGate)
                    {
                        _externalConflictPages.Add(pageNumber);
                    }
                }
                TryReadExternalLockHolder(out holderUser, out holderMachine);
                return false;
            }
            if (delayMs > 0)
            {
                Thread.Sleep(delayMs);
            }
        }
    }

    /// <summary>Release one ref-count of the live OS page lock on <paramref name="pageNumber"/>.</summary>
    public void ReleaseExternalPageLock(ulong pageNumber)
    {
        lock (_nativeLockGate)
        {
            if (!_pageEditLocks.TryGetValue(pageNumber, out var existing))
            {
                return;
            }
            if (existing.RefCount > 1)
            {
                _pageEditLocks[pageNumber] = (existing.RefCount - 1, existing.Grant);
                return;
            }
            _pageEditLocks.Remove(pageNumber);
            if (_fullPath.Length > 0)
            {
                SameThreadOsLockTracker.Unregister(this, _fullPath, OsLockKind.PageExclusive, pageNumber);
            }
            _nativeLocks?.Release(existing.Grant);
        }
    }

    /// <summary>
    /// Acquire a ref-counted live OS row-level edit lock (<c>Jet OLEDB:Database Locking Mode = 1</c>) on
    /// (<paramref name="pageNumber"/>, <paramref name="rowSlot"/>): holds a SHARED lock on
    /// <see cref="CompanionLockOffsets.PageLockOffset"/> (compatible with other row-level editors on different rows of the same
    /// page, incompatible with page-level writers/DAO) plus an EXCLUSIVE 1-byte lock at <see cref="RowLockOffset"/>
    /// (<c>evidence/r-q100-ready-gate/lock-xproc-pessimistic-page-vs-row-and-timeout-accdb-mdb</c> <c>9e1e971ea2.a1</c>
    /// calls a:59, b:49..52, a:179, b:186..189; <c>evidence/r-lock-3-4-txn/write-timing-ado-lock-mode-row</c>).
    /// </summary>
    public bool TryAcquireExternalRowLock(
        ulong pageNumber,
        int rowSlot,
        LockWaitPolicy waitPolicy,
        out string holderUser,
        out string holderMachine,
        out ExternalPageLockConflict conflict)
    {
        conflict = ExternalPageLockConflict.None;
        holderUser = "Admin";
        holderMachine = LocalMachineName;
        if (Exclusive || ReadOnly)
        {
            return true;
        }
        if ((uint)rowSlot >= (uint)CompanionLockOffsets.MaxRowSlotsPerPage)
        {
            return TryAcquireExternalPageLock(pageNumber, waitPolicy, out holderUser, out holderMachine, out conflict);
        }
        INativeRangeAdapter? adapter;
        string fullPath;
        lock (_nativeLockGate)
        {
            if (_lockFile is null || _nativeLocks is null)
            {
                conflict = ExternalPageLockConflict.PageLocked;
                return false;
            }
            if (_rowEditLocks.TryGetValue((pageNumber, rowSlot), out var existingRow))
            {
                _rowEditLocks[(pageNumber, rowSlot)] = (existingRow.RefCount + 1, existingRow.Grant);
                _rowLocksPerPage[pageNumber] = _rowLocksPerPage.GetValueOrDefault(pageNumber) + 1;
                return true;
            }
            adapter = _nativeLocks;
            fullPath = _fullPath;
        }

        // II-09 §20 (evidence/r-lock-mixed-engine/lock-mixed-slot-and-table-ranges-accdb-mdb 87ff383cba.a1,
        // e1c4869c22.a1): row-mode edit lock is 1 exclusive byte at 0x2000_0000 + (p << 9) + 1 + r (r in 0..255).
        // Automatically collides with any page lock [base+1, base+258) and with same-row editors, while allowing
        // concurrent row editors on different rows of the same page.
        ulong rowOffset = RowLockOffset(pageNumber, rowSlot);
        ulong rowKey = RowTrackerKey(pageNumber, rowSlot);
        int retries = Math.Max(0, waitPolicy.Retries);
        int delayMs = Math.Max(0, (int)waitPolicy.Delay.TotalMilliseconds);

        for (int attempt = 0; ; attempt++)
        {
            NativeRangeAcquireResult rowRes = adapter.Acquire(CreateLockFileRequest(rowOffset, 1UL, NativeLockMode.Exclusive));
            if (rowRes.Granted && rowRes.Grant is not null)
            {
                lock (_nativeLockGate)
                {
                    if (_lockFile is null || _nativeLocks is null)
                    {
                        adapter.Release(rowRes.Grant);
                        conflict = ExternalPageLockConflict.PageLocked;
                        return false;
                    }
                    int pageRowCount = _rowLocksPerPage.GetValueOrDefault(pageNumber);
                    _rowLocksPerPage[pageNumber] = pageRowCount + 1;
                    if (pageRowCount == 0 && fullPath.Length > 0)
                    {
                        SameThreadOsLockTracker.Register(this, fullPath, OsLockKind.PageShared, pageNumber);
                    }
                    if (_rowEditLocks.TryGetValue((pageNumber, rowSlot), out var racedRow))
                    {
                        adapter.Release(rowRes.Grant);
                        _rowEditLocks[(pageNumber, rowSlot)] = (racedRow.RefCount + 1, racedRow.Grant);
                    }
                    else
                    {
                        _rowEditLocks[(pageNumber, rowSlot)] = (1, rowRes.Grant);
                        if (fullPath.Length > 0)
                        {
                            SameThreadOsLockTracker.Register(this, fullPath, OsLockKind.RowExclusive, rowKey);
                        }
                    }
                }
                return true;
            }
            if (attempt >= retries
                || (fullPath.Length > 0
                    && (SameThreadOsLockTracker.IsHeldByOtherOnCurrentThread(this, fullPath, OsLockKind.PageExclusive, pageNumber)
                        || SameThreadOsLockTracker.IsHeldByOtherOnCurrentThread(this, fullPath, OsLockKind.RowExclusive, rowKey))))
            {
                ulong sentinelOffset = CompanionLockOffsets.PageLockSentinelOffset(pageNumber);
                NativeRangeAcquireResult sentinelProbe = adapter.Acquire(CreateLockFileRequest(sentinelOffset, 1UL, NativeLockMode.Exclusive));
                if (sentinelProbe.Granted && sentinelProbe.Grant is not null)
                {
                    adapter.Release(sentinelProbe.Grant);
                    conflict = ExternalPageLockConflict.RowLocked;
                }
                else
                {
                    conflict = ExternalPageLockConflict.PageLocked;
                }
                TryReadExternalLockHolder(out holderUser, out holderMachine);
                return false;
            }
            if (delayMs > 0)
            {
                Thread.Sleep(delayMs);
            }
        }
    }

    /// <summary>Release one ref-count of the live OS row lock acquired by <see cref="TryAcquireExternalRowLock"/>.</summary>
    public void ReleaseExternalRowLock(ulong pageNumber, int rowSlot)
    {
        if ((uint)rowSlot >= (uint)CompanionLockOffsets.MaxRowSlotsPerPage)
        {
            ReleaseExternalPageLock(pageNumber);
            return;
        }
        lock (_nativeLockGate)
        {
            if (!_rowEditLocks.TryGetValue((pageNumber, rowSlot), out var existingRow))
            {
                return;
            }
            if (existingRow.RefCount > 1)
            {
                _rowEditLocks[(pageNumber, rowSlot)] = (existingRow.RefCount - 1, existingRow.Grant);
            }
            else
            {
                _rowEditLocks.Remove((pageNumber, rowSlot));
                if (_fullPath.Length > 0)
                {
                    SameThreadOsLockTracker.Unregister(this, _fullPath, OsLockKind.RowExclusive, RowTrackerKey(pageNumber, rowSlot));
                }
                _nativeLocks?.Release(existingRow.Grant);
            }
            if (_rowLocksPerPage.TryGetValue(pageNumber, out int pageRowCount))
            {
                if (pageRowCount > 1)
                {
                    _rowLocksPerPage[pageNumber] = pageRowCount - 1;
                }
                else
                {
                    _rowLocksPerPage.Remove(pageNumber);
                    if (_fullPath.Length > 0)
                    {
                        SameThreadOsLockTracker.Unregister(this, _fullPath, OsLockKind.PageShared, pageNumber);
                    }
                }
            }
        }
    }

    private bool TryProbeBandExcludingSlot(INativeRangeAdapter adapter, ulong bandStart, int bandLength, int ownSlotZeroBased)
    {
        if (ownSlotZeroBased < 0 || ownSlotZeroBased >= bandLength)
        {
            NativeRangeAcquireResult whole = adapter.Acquire(CreateLockFileRequest(bandStart, (ulong)bandLength, NativeLockMode.Exclusive));
            if (whole.Granted && whole.Grant is not null)
            {
                adapter.Release(whole.Grant);
                return true;
            }
            return false;
        }
        if (ownSlotZeroBased > 0)
        {
            NativeRangeAcquireResult left = adapter.Acquire(CreateLockFileRequest(bandStart, (ulong)ownSlotZeroBased, NativeLockMode.Exclusive));
            if (!left.Granted || left.Grant is null)
            {
                return false;
            }
            adapter.Release(left.Grant);
        }
        int rightCount = bandLength - ownSlotZeroBased - 1;
        if (rightCount > 0)
        {
            ulong rightStart = checked(bandStart + (ulong)ownSlotZeroBased + 1UL);
            NativeRangeAcquireResult right = adapter.Acquire(CreateLockFileRequest(rightStart, (ulong)rightCount, NativeLockMode.Exclusive));
            if (!right.Granted || right.Grant is null)
            {
                return false;
            }
            adapter.Release(right.Grant);
        }
        return true;
    }

    private NativeGrant? AcquireDatabaseLockModeInitMutex(INativeRangeAdapter adapter)
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            NativeRangeAcquireResult res = adapter.Acquire(CreateLockFileRequest(DatabaseLockModeInitMutexOffset, 1UL, NativeLockMode.Exclusive));
            if (res.Granted && res.Grant is not null)
            {
                return res.Grant;
            }
            Thread.Sleep(5);
        }
        return null;
    }

    private NativeRangeRequest CreateLockFileRequest(ulong offset, ulong length, NativeLockMode mode) => new()
    {
        RequestId = Interlocked.Increment(ref _nextNativeLockRequestId),
        Generation = 1,
        LogicalOwnerId = new LockerId(1),
        FileSessionIncarnation = _file?.Incarnation ?? 1UL,
        TargetHandleOwner = "session",
        ResourceNamespace = NativeResourceNamespace.LockFile,
        Offset = offset,
        Length = length,
        SharedOrExclusive = mode,
        WaitIntent = NativeWaitIntent.Immediate,
    };

    /// <summary>
    /// Refresh clean cached pages when an external OS process (not tracked by our process-local
    /// <see cref="InProcessFileCoordinator"/>) modified the shared database file on disk.
    /// </summary>
    public bool RefreshIfExternalOsWrite()
    {
        if (Exclusive || _file is not { } file)
        {
            return false;
        }
        ulong diskExtent = Math.Max(_extentPages, _fileCoordinator?.DiskExtentPages ?? 0UL);
        DetectExternalOsWrite(file, ref diskExtent);
        if (!TrySnapshotPendingExternalRefreshEpoch(out long refreshEpoch))
        {
            return false;
        }
        if (diskExtent > _extentPages)
        {
            _extentPages = diskExtent;
            Cache.NoteExtent(diskExtent);
            _relationshipContext = null;
        }
        ulong[] externalConflictPages = TakeExternalConflictPages();
        Volatile.Write(ref _lastDiskRefreshTickMs, Environment.TickCount64);
        Volatile.Write(ref _testExternalWriteAdvanceMs, 0);
        ResetExternalPollThrottle();
        ExternalInvalidationReceipt fullReceipt = Cache.RefreshFromFile(pages: null);
        if (!fullReceipt.SessionClosed)
        {
            if (fullReceipt.SkippedActiveLoadPages.Count == 0)
            {
                CompleteFullExternalOsRefresh(refreshEpoch);
            }
            else if (externalConflictPages.Length > 0)
            {
                RequeueSkippedExternalConflictPages(externalConflictPages, fullReceipt.SkippedActiveLoadPages);
            }
            RequeueSkippedPages(fullReceipt.SkippedActiveLoadPages, clearedConflictPages: null, Math.Max(diskExtent, _extentPages));
            RetireAllEditContexts();
        }
        return !fullReceipt.SessionClosed;
    }

    /// <summary>
    /// Refresh only catalog pages (<c>MSysObjects</c> / system tables and their LVAL/index pages) and user-table
    /// <c>TableDef</c>/usage-map metadata pages when an external OS process wrote the database file, while keeping
    /// cached user-table data and index pages untouched so depth-0 <c>Jet OLEDB:Page Timeout</c> staleness stays
    /// intact (<c>evidence/r-q104-ready-gate/lock-xproc-compact-and-ddl-under-ado-accdb-mdb</c> <c>41c3afcc2c.a1</c>
    /// calls a:27-35, a:47-55; <c>evidence/r-oledb-odbc/txn-two-process</c> <c>6a3d7f3f3d.a1</c> call b:40;
    /// <c>evidence/r-oledb-odbc/update-others-visible</c> <c>f1d10465be.a1</c> call 111).
    /// </summary>
    public bool RefreshCatalogOnlyIfExternalOsWrite()
    {
        if (Exclusive || _file is not { } file)
        {
            return false;
        }
        ulong diskExtent = Math.Max(_extentPages, _fileCoordinator?.DiskExtentPages ?? 0UL);
        DetectExternalOsWrite(file, ref diskExtent);
        if (!TrySnapshotPendingExternalRefreshEpoch(out _))
        {
            return false;
        }
        if (diskExtent > _extentPages)
        {
            _extentPages = diskExtent;
            Cache.NoteExtent(diskExtent);
            _relationshipContext = null;
        }
        var pages = new HashSet<ulong> { 0UL, 1UL, 2UL };
        var source = new PageSource(Cache);
        foreach (CatalogEntry entry in Catalog.LocalTables(Format))
        {
            pages.Add((ulong)entry.Id);
            if (Definition(entry, out _) is not { } table)
            {
                continue;
            }
            pages.Add(table.FirstPage);
            if (table.OwnedMap.Page != 0)
            {
                pages.Add(table.OwnedMap.Page);
            }
            if (table.FreeMap.Page != 0)
            {
                pages.Add(table.FreeMap.Page);
            }
            bool isSystemCatalog = entry.Id == 2
                || entry.Name.Equals("MSysObjects", StringComparison.OrdinalIgnoreCase)
                || entry.Name.Equals("MSysACEs", StringComparison.OrdinalIgnoreCase)
                || entry.Name.Equals("MSysQueries", StringComparison.OrdinalIgnoreCase)
                || entry.Name.Equals("MSysRelationships", StringComparison.OrdinalIgnoreCase)
                || entry.Name.Equals("MSysComplexColumns", StringComparison.OrdinalIgnoreCase);
            if (!isSystemCatalog)
            {
                continue;
            }
            AddUsageMapPages(source, table.OwnedMap, pages);
            AddUsageMapPages(source, table.FreeMap, pages);
            foreach (PhysicalIndex ix in table.PhysicalIndexes)
            {
                if (ix.RootPage != 0)
                {
                    pages.Add(ix.RootPage);
                }
                if (ix.OwnedMap.Page != 0)
                {
                    pages.Add(ix.OwnedMap.Page);
                    AddUsageMapPages(source, ix.OwnedMap, pages);
                }
            }
            foreach (LvalColumnMapSpec lm in table.LongValueMaps)
            {
                if (lm.OwnedMap.Page != 0)
                {
                    pages.Add(lm.OwnedMap.Page);
                    AddUsageMapPages(source, lm.OwnedMap, pages);
                }
                if (lm.FreeMap.Page != 0)
                {
                    pages.Add(lm.FreeMap.Page);
                    AddUsageMapPages(source, lm.FreeMap, pages);
                }
            }
        }
        ExternalInvalidationReceipt receipt = Cache.RefreshFromFile(pages);
        if (!receipt.SessionClosed && receipt.InvalidatedPages.Count > 0)
        {
            ExpressionPrograms.InvalidateSchema();
            PlanCache.InvalidateSchema();
        }
        return !receipt.SessionClosed;
    }

    /// <summary>Optional encryption page wrapper over this session's file, for live <c>Database.NewPassword</c> cipher swaps.</summary>
    public EncryptedDatabaseFile? EncryptedFile => _encryptedFile;

    public string? FilePath => _file?.FullPath;

    /// <summary>Page number of the pending deferred TableDef commit created by <c>TableDef.Fields.Append</c>, if any (shared across pooled handles; r-dao-1b/coll-append-field-existing-rows).</summary>
    public ulong? LastDeferredFieldAppendPage { get; set; }

    public PageCache Cache { get; }

    /// <summary>Live file-extent policy shared with this session's <see cref="FilePageSource"/> (A-04 §§6.2, 6.6).</summary>
    public FileExtentPolicy ExtentPolicy { get; }

    public FileProfile Profile { get; private set; }

    public FormatDescriptor Format => Profile.Descriptor;

    public DatabaseHeader Header { get; private set; }

    /// <summary>Current Large-File Mode admission state (<c>Standard</c>, <c>LargeCapable</c>, <c>LargeActive</c>, or <c>UnsealedOversizedRecovery</c>; A-04 §2.1, <c>Astra C1</c>).</summary>
    public LargeFileAdmissionDecision LargeFileAdmission { get; private set; }

    /// <summary>Lifecycle state from <see cref="LargeFileAdmission"/>.</summary>
    public LargeFileState LargeFileState => LargeFileAdmission.State;

    /// <summary>The catalog as committed; read again after each published catalog change.</summary>
    public CatalogSnapshot Catalog { get; private set; }

    /// <summary>
    /// The file's extent in pages: the larger of the extent at open (or after this session's last catalog change,
    /// W-07/native-metadata-write) and the extent the cache's writers have allocated (<see cref="PageCache.KnownExtentPages"/>:
    /// a row publication that took a page past the file, W-05/growth-structural-closure, r-q16-overflow).
    /// </summary>
    public ulong PageCount => Math.Max(_extentPages, Cache.KnownExtentPages);

    public bool ReadOnly { get; private set; }

    /// <summary>
    /// Admit a read/write binding beside this read-only session (R-LOCK-2 RO-INPROC; W-05 <c>6xzx</c>): a shared
    /// read-only first binding admits a shared read/write second one in the process, which then writes through this
    /// session's cache while the read-only binding keeps its own read-only state
    /// (<c>evidence/r-q46-dao-ddl-multi/mh-rwro-*</c> part 2: <c>dbRo.Updatable</c> 0, <c>dbRw</c>'s INSERT visible to
    /// <c>dbRo</c>'s fresh snapshot before any byte reached the file). ACE gives the writer a lock-file slot of its own
    /// (the <c>.laccdb</c>/<c>.ldb</c> grows 64 to 128 B at that open), held here as <paramref name="writerSlot"/> until the
    /// session's lock file is released. The writer lease is taken at the first publication as for any writable session.
    /// </summary>
    public void AdmitWriter(ICompanionLockFile? writerSlot)
    {
        ICompanionLockFile? prior = null;
        bool promotedPrimaryLockFile = false;
        lock (_nativeLockGate)
        {
            if (_file is null)
            {
                writerSlot?.Dispose();
                throw new ObjectDisposedException(nameof(ComDatabaseSession));
            }
            if (!Exclusive && _lockFile is null)
            {
                if (writerSlot is null)
                {
                    throw new InvalidOperationException("A non-exclusive writable session requires a companion lock file (.laccdb/.ldb).");
                }
                INativeRangeAdapter adapter = writerSlot.CreateRangeAdapter("session", disposeLockFileWithAdapter: false);
                _lockFile = writerSlot;
                _nativeLocks = adapter;
                promotedPrimaryLockFile = true;
            }
            else if (!ReferenceEquals(_writerLockFile, writerSlot))
            {
                prior = _writerLockFile;
                _writerLockFile = writerSlot;
            }
            ReadOnly = false;
        }
        if (promotedPrimaryLockFile)
        {
            ConfigureDatabaseLockMode(preferRowLevel: false);
        }
        _fileCoordinator?.UpdateSessionReadOnly(this, readOnly: false);
        prior?.Dispose();
    }

    /// <summary>
    /// Open a candidate <see cref="Admission.SharedReadWrite"/> handle alongside this session's
    /// <see cref="Admission.SharedReadOnly"/> handle without mutating the active handle until
    /// <see cref="CommitFileSharedReadWriteUpgrade"/> is called.
    /// </summary>
    public OpenResult TryOpenFileSharedReadWriteCandidate(out WindowsFile? candidate)
    {
        if (_file is { } file)
        {
            return file.TryOpenSharedReadWriteCandidate(out candidate);
        }
        candidate = null;
        return new OpenResult(null, 6, false);
    }

    /// <summary>Atomically commit a validated <paramref name="candidate"/> handle into the backing <see cref="SessionFile"/>.</summary>
    public bool CommitFileSharedReadWriteUpgrade(WindowsFile? candidate)
    {
        if (_file is { } file)
        {
            return file.CommitSharedReadWriteUpgrade(candidate);
        }
        candidate?.Dispose();
        return false;
    }

    /// <summary>
    /// Upgrade the backing <see cref="SessionFile"/> from <see cref="Admission.SharedReadOnly"/> to
    /// <see cref="Admission.SharedReadWrite"/> when a writable binding joins a read-only pooled session.
    /// </summary>
    public OpenResult UpgradeFileToSharedReadWrite() =>
        _file is { } file ? file.UpgradeToSharedReadWrite() : new OpenResult(null, 6, false);

    /// <summary>
    /// Whether this session opened or created the database exclusively (no <c>.laccdb</c>/<c>.ldb</c> lock file),
    /// selecting page-0 commit counter slot <c>[0x0E00, 0x0E02)</c> instead of the shared slot <c>[0x0E02, 0x0E04)</c>
    /// (R-FMT-2; R-CRASH-1 CRASH-ORDER; evidence/r-q41-create-session-counter).
    /// </summary>
    public bool Exclusive { get; }

    /// <summary>True when the first pooled open of this session was shared ReadOnly, selecting slot <c>[0x0E04, 0x0E06)</c> (<c>evidence/r-q52-ddl-make-domain/mh-rofirst-dynaset-edit-*</c>).</summary>
    public bool ReadOnlyFirst => !Exclusive && ReadOnlyAtOpen;

    private bool ReadOnlyAtOpen { get; }

    public bool Closed => _file is null;

    /// <summary>The reason a statement or schema write cannot run against this session's current catalog, or null.</summary>
    public string? SchemaFailure => _schemaFailure;

    /// <summary>The saved queries (II-06 §8), read once per session at first use; null when they cannot be read.</summary>
    public QueryCatalog? Queries
    {
        get
        {
            if (_queries is null && _queriesFailure is null)
            {
                _queries = QueryCatalog.Read(Cache, Format, Catalog, PageCount, out _queriesFailure);
            }
            return _queries;
        }
    }

    /// <summary>
    /// Reads saved queries (<c>MSysQueries</c>) over an optional transaction <paramref name="overlay"/> without mutating
    /// the committed session cache (BUG-CRB-037).
    /// </summary>
    public QueryCatalog? ReadQueries(out string? failure, PrivateOverlay? overlay = null, CatalogSnapshot? catalog = null, ulong? pageCount = null)
    {
        if (overlay is null && catalog is null && pageCount is null)
        {
            QueryCatalog? cached = Queries;
            failure = _queriesFailure;
            return cached;
        }
        ulong extent = pageCount ?? (overlay is null ? PageCount : PageAllocator.ExtentOf(Cache, PageCount, overlay));
        return QueryCatalog.Read(Cache, Format, catalog ?? Catalog, extent, out failure, overlay);
    }

    /// <summary>The reason <see cref="Queries"/> could not be read, or null.</summary>
    public string? QueriesFailure => _queriesFailure;

    /// <summary>
    /// The database sort order's text compare for its expressions (II-10 §14: Database compare mode; W-06/restricted-scalar),
    /// made once per session from page 0's sort descriptor; null outside the General family.
    /// </summary>
    public CalcDb.Expressions.DatabaseCollation? Collation
    {
        get
        {
            if (!_collationMade)
            {
                _collation = CalcDb.Expressions.DatabaseCollation.For(Header.SortOrder);
                _collationMade = true;
            }
            return _collation;
        }
    }

    /// <summary>
    /// The one <see cref="ExpressionContext"/> factory for this session (R-EXPR-1 EXPR-LOCALE: <see cref="SessionLocale.Lcid"/>,
    /// never the thread's; II-10 §14: Database compare with the file's sort order, plus Windows Text compare for
    /// <c>InStr</c>/<c>StrComp</c> compare=1 and omitted compare).
    /// </summary>
    public ExpressionContext CreateExpressionContext(ExpressionUse use) =>
        new(SessionLocale.Lcid, TextCompareMode.Database, Collation, use, WindowsTextCollation.For(SessionLocale.Lcid));

    /// <summary>True when an unresolved recovery failure (e.g. failed ACCDB <c>NewPassword</c> rollback) has quarantined this session against further ordinary mutations (<c>BUG-REKEY-RESTORE</c> / <c>R-ENC-1 ENC-FAIL</c>).</summary>
    public bool IsRecoveryQuarantined => _recoveryQuarantineReason is not null;

    /// <summary>Diagnostic reason this session is quarantined after an unresolved recovery failure, or null.</summary>
    public string? RecoveryQuarantineReason => _recoveryQuarantineReason;

    /// <summary>Quarantine this session and its <see cref="PageCache"/> against further ordinary mutation after an unresolved recovery failure.</summary>
    public void QuarantineUnresolvedRecovery(string reason)
    {
        string normalized = string.IsNullOrWhiteSpace(reason)
            ? "the session is quarantined after an unresolved recovery failure"
            : reason;
        Interlocked.CompareExchange(ref _recoveryQuarantineReason, normalized, null);
        Cache.CloseOrdinaryAdmission();
    }

    /// <summary>
    /// The session's writable file for a publication of this session's cache (W-05/same-width-mutation;
    /// <see cref="SessionFile.TakeWriterLease"/>): a read-only session never writes; otherwise the writer lease is taken
    /// on the explicit reopen path at the first publication and kept until close.
    /// </summary>
    public IPositionedFile? Writable(IReadOnlyCollection<ulong> pages, out string? failure)
    {
        if (_recoveryQuarantineReason is { } quarantineReason)
        {
            failure = quarantineReason;
            return null;
        }
        if (_file is not { } file)
        {
            failure = $"the {_ownerLabel} is closed";
            return null;
        }
        if (ReadOnly)
        {
            failure = $"the {_ownerLabel} was opened read-only";
            return null;
        }
        if (LargeFileState == LargeFileState.UnsealedOversizedRecovery)
        {
            failure = LargeFileAdmission.FailureDetail
                ?? $"the {_ownerLabel} is an unsealed oversized database (Astra C1 UnsealedOversizedRecovery); ordinary writes are refused until Page 0 bit 0x80 is explicitly sealed";
            return null;
        }
        if (!Exclusive && !HasExternalLockFile)
        {
            failure = $"the shared writable {_ownerLabel} has no companion lock file (.laccdb/.ldb)";
            return null;
        }
        failure = file.TakeWriterLease(Cache, pages, _encryptedFile?.ActiveCipher);
        return failure is null ? (_encryptedFile ?? (IPositionedFile)file) : null;
    }

    IPositionedFile? IPublicationTarget.Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
    {
        if (!ReferenceEquals(cache, Cache))
        {
            failure = $"cache does not belong to this {_ownerLabel}";
            return null;
        }
        return Writable(pages, out failure);
    }

    bool IPublicationTarget.IsExclusiveSession(PageCache cache) => ReferenceEquals(cache, Cache) && Exclusive;

    bool IPublicationTarget.IsSecondaryCommitSlot(PageCache cache) => ReferenceEquals(cache, Cache) && (ReadOnlyFirst || _lockFile?.Slot == 2);

    /// <summary>The process-local cross-session coordinator for this file, if attached.</summary>
    public InProcessFileCoordinator? FileCoordinator => _fileCoordinator;

    /// <summary>
    /// Attach this session to its process-local <see cref="InProcessFileCoordinator"/> so disk flushes are recorded
    /// for peer sessions and write-lock acquisitions refresh externally modified target pages (R-LOCK-3 / r-q50-jk44-ddl-vis).
    /// </summary>
    public void AttachFileCoordinator(InProcessFileCoordinator coordinator, EngineKind kind)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ObjectDisposedException.ThrowIf(_file is null, this);
        if (_fileCoordinator is not null)
        {
            throw new InvalidOperationException("This session is already attached to a file coordinator.");
        }

        coordinator.RegisterSession(this, kind, Exclusive, ReadOnly);
        InstallCoordinatorCallbacks(coordinator, kind);
    }

    /// <summary>
    /// Atomically check <see cref="InProcessFileCoordinator.HasExclusiveConflict"/> and attach this session under the
    /// coordinator's gate so concurrent linked-table or async opens cannot attach beside an exclusive in-process holder.
    /// </summary>
    public bool TryAttachFileCoordinator(
        InProcessFileCoordinator coordinator,
        EngineKind kind,
        out EngineKind holderKind,
        out bool holderExclusive,
        out bool holderReadOnly,
        out FileFormat? format)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ObjectDisposedException.ThrowIf(_file is null, this);
        if (_fileCoordinator is not null)
        {
            throw new InvalidOperationException("This session is already attached to a file coordinator.");
        }

        if (!coordinator.TryAttachSession(this, kind, Exclusive, ReadOnly, out holderKind, out holderExclusive, out holderReadOnly, out format))
        {
            return false;
        }
        InstallCoordinatorCallbacks(coordinator, kind);
        return true;
    }

    private void InstallCoordinatorCallbacks(InProcessFileCoordinator coordinator, EngineKind kind)
    {
        try
        {
            _fileCoordinator = coordinator;
            _attachedEngineKind = kind;
            if (_file is { } file)
            {
                file.OnPagesWritten = (pages, extentPages) =>
                {
                    if (pages.Count > 0)
                    {
                        lock (_externalRefreshGate)
                        {
                            if (_externalPreservedRowCounts.Count > 0)
                            {
                                if (pages is List<ulong> pageList)
                                {
                                    for (int i = 0; i < pageList.Count; i++)
                                    {
                                        ulong p = pageList[i];
                                        if (p <= int.MaxValue)
                                        {
                                            _externalPreservedRowCounts.Remove((int)p);
                                        }
                                    }
                                }
                                else if (pages is ulong[] pageArr)
                                {
                                    for (int i = 0; i < pageArr.Length; i++)
                                    {
                                        ulong p = pageArr[i];
                                        if (p <= int.MaxValue)
                                        {
                                            _externalPreservedRowCounts.Remove((int)p);
                                        }
                                    }
                                }
                                else
                                {
                                    foreach (ulong p in pages)
                                    {
                                        if (p <= int.MaxValue)
                                        {
                                            _externalPreservedRowCounts.Remove((int)p);
                                        }
                                    }
                                }
                            }
                        }
                    }
                    coordinator.RecordDiskWrite(this, pages, extentPages, t_activeWriteLocker, file.LastLocalWriteUtc);
                    ResetExternalPollThrottle();
                };
                file.OnLocalPage0Written = page0Bytes => coordinator.RecordLocalPage0Snapshot(page0Bytes);
                file.OnFlushed = utc =>
                {
                    coordinator.RecordLocalFlush(utc, file, Format.PageSize);
                    lock (_externalRefreshGate)
                    {
                        _lastObservedDiskPage0 = null;
                    }
                    ResetExternalPollThrottle();
                };
            }
            Cache.OnWriteLockAcquired = (_, resources) =>
            {
                if (resources.Count == 0)
                {
                    return;
                }
                ulong[] targets = new ulong[resources.Count + 1];
                targets[0] = 0;
                for (int i = 0; i < resources.Count; i++)
                {
                    targets[i + 1] = resources[i].Page;
                }
                RefreshExternallyModifiedPages(targets);
            };
        }
        catch
        {
            if (_file is { } file)
            {
                file.OnPagesWritten = null;
                file.OnLocalPage0Written = null;
                file.OnFlushed = null;
            }
            Cache.OnWriteLockAcquired = null;
            _fileCoordinator = null;
            _attachedEngineKind = null;
            FileSessionPool.UnregisterSession(coordinator, this);
            throw;
        }
    }

    /// <summary>
    /// Refresh clean cached pages written to disk by other in-process sessions or external OS processes (targeted pages
    /// when <paramref name="filterPages"/> is given, or all externally modified pages when null, including uncoordinated
    /// OS-level writes when <see cref="DBEngine.Idle(8)"/> / <c>dbRefreshCache</c> or <c>dbPageTimeout</c> runs;
    /// <c>evidence/r-q62-ready-gate/cross-session-refresh-cache-idle8-accdb</c>,
    /// <c>evidence/r-lock-3-4-txn/txn-local-xproc-other-table</c> <c>05adce458b.a1</c> call a:42).
    /// Re-queues any <see cref="ExternalInvalidationReceipt.SkippedActiveLoadPages"/> on the file coordinator so
    /// active-load pages are never permanently dropped (BUG-CRB-068).
    /// </summary>
    public bool RefreshExternallyModifiedPages(IReadOnlyCollection<ulong>? filterPages = null)
    {
        ulong[] modified = [];
        HashSet<ulong>? clearedConflictPages = null;
        bool coordFullRefreshPending = false;
        ulong diskExtent = _extentPages;
        if (_fileCoordinator is { } coordinator)
        {
            modified = coordinator.TakeExternallyModifiedPages(this, filterPages, out ulong coordExtent, out clearedConflictPages, out coordFullRefreshPending);
            ulong knownCoordExtent = Math.Max(coordExtent, coordinator.DiskExtentPages);
            if (knownCoordExtent > diskExtent)
            {
                diskExtent = knownCoordExtent;
            }
        }

        bool checkExternalOs = _file is not null
            && !Exclusive
            && (filterPages is null || ContainsPage(filterPages, 0UL));
        if (checkExternalOs)
        {
            DetectExternalOsWrite(_file!, ref diskExtent);
        }

        long refreshEpoch = 0;
        bool hasPendingExternal = !Exclusive
            && _file is not null
            && TrySnapshotPendingExternalRefreshEpoch(out refreshEpoch);
        bool extentGrew = diskExtent > _extentPages;
        if (extentGrew)
        {
            _extentPages = diskExtent;
            Cache.NoteExtent(diskExtent);
            _relationshipContext = null;
        }
        if (filterPages is null)
        {
            Volatile.Write(ref _lastDiskRefreshTickMs, Environment.TickCount64);
            Volatile.Write(ref _testExternalWriteAdvanceMs, 0);
            ResetExternalPollThrottle();
        }

        if ((hasPendingExternal || coordFullRefreshPending) && filterPages is null)
        {
            CaptureResidentExternalRowCounts(targetPages: null);
            ulong[] externalConflictPages = TakeExternalConflictPages();
            ExternalInvalidationReceipt fullReceipt = Cache.RefreshFromFile(pages: null);
            if (!fullReceipt.SessionClosed)
            {
                if (hasPendingExternal)
                {
                    if (fullReceipt.SkippedActiveLoadPages.Count == 0)
                    {
                        CompleteFullExternalOsRefresh(refreshEpoch);
                    }
                    else if (externalConflictPages.Length > 0)
                    {
                        RequeueSkippedExternalConflictPages(externalConflictPages, fullReceipt.SkippedActiveLoadPages);
                    }
                }
                RequeueSkippedPages(fullReceipt.SkippedActiveLoadPages, clearedConflictPages, Math.Max(diskExtent, _extentPages));
                RetireAllEditContexts();
            }
            return !fullReceipt.SessionClosed;
        }

        IReadOnlyCollection<ulong>? targets;
        if (hasPendingExternal && filterPages is not null)
        {
            // Targeted write-path refresh (e.g. UPDATE T / Edit on T / RefreshTableBeforeWrite("T")):
            // refresh ONLY pages in filterPages not yet refreshed at refreshEpoch (plus any in-process coordinator
            // modified pages), leaving unrelated cached tables (e.g. U in
            // evidence/r-lock-3-4-txn/txn-local-xproc-other-table 05adce458b.a1 call a:42) stale until DBEngine.Idle(8)
            // or dbPageTimeout expiry, and avoiding redundant TableEditContext/AutoNumberCounter retirement on repeated
            // writes to T within the same external-write epoch.
            targets = CollectUnrefreshedTargets(filterPages, modified, refreshEpoch);
        }
        else if (modified.Length > 0)
        {
            targets = modified;
        }
        else
        {
            return extentGrew;
        }

        if (targets.Count == 0)
        {
            return extentGrew;
        }
        CaptureResidentExternalRowCounts(targets);
        ExternalInvalidationReceipt receipt = Cache.RefreshFromFile(targets);
        if (receipt.SessionClosed)
        {
            return false;
        }
        if (hasPendingExternal && filterPages is not null)
        {
            MarkTargetedExternalPagesRefreshed(targets, receipt.SkippedActiveLoadPages, refreshEpoch);
        }
        if (receipt.InvalidatedPages.Count > 0)
        {
            lock (_nativeLockGate)
            {
                if (_externalConflictPages.Count > 0)
                {
                    foreach (ulong p in receipt.InvalidatedPages)
                    {
                        _externalConflictPages.Remove(p);
                    }
                }
            }
        }
        RequeueSkippedPages(receipt.SkippedActiveLoadPages, clearedConflictPages, Math.Max(diskExtent, _extentPages));
        RetireEditContextsForPages(receipt.InvalidatedPages);
        return receipt.InvalidatedPages.Count > 0 || extentGrew;
    }

    /// <summary>
    /// Return the pre-external-refresh <c>TableDef.RowCount</c> preserved for <paramref name="tableEntryId"/> while
    /// this pooled session remains open (<c>evidence/r-q101-ready-gate/lock-xproc-recordcount-and-optimistic-partial-accdb-mdb</c>
    /// <c>0694cf44ba.a1</c> calls b:37-102, b:190-255: peer cross-process INSERT/DELETE does not update cached
    /// <c>TableDef.RecordCount</c> or table-type <c>Recordset.RecordCount</c> across <c>Idle(8)</c>,
    /// <c>TableDefs.Refresh</c>, or a secondary <c>ReadOnly</c> <c>OpenDatabase</c> while this session stays open).
    /// </summary>
    public int? TryGetExternalPreservedRowCount(int tableEntryId)
    {
        lock (_externalRefreshGate)
        {
            return _externalPreservedRowCounts.TryGetValue(tableEntryId, out int count) ? count : null;
        }
    }

    /// <summary>Forget any externally preserved <c>RowCount</c> for <paramref name="tableEntryId"/> (e.g. after external table drop).</summary>
    public void ClearExternalPreservedRowCount(int tableEntryId)
    {
        lock (_externalRefreshGate)
        {
            _externalPreservedRowCounts.Remove(tableEntryId);
        }
    }

    private void CaptureResidentExternalRowCounts(IReadOnlyCollection<ulong>? targetPages)
    {
        if (Exclusive || _file is null)
        {
            return;
        }
        foreach (CatalogEntry entry in Catalog.LocalTables(Format))
        {
            if (entry.Id <= 0)
            {
                continue;
            }
            ulong tdefPage = (ulong)(uint)entry.Id;
            if (targetPages is not null && !ContainsPage(targetPages, tdefPage))
            {
                continue;
            }
            if (!Cache.IsPageResident(tdefPage))
            {
                continue;
            }
            lock (_externalRefreshGate)
            {
                if (_externalPreservedRowCounts.ContainsKey(entry.Id))
                {
                    continue;
                }
            }
            using PinLeaseResult pin = Cache.PinLease(tdefPage);
            if (!pin.Succeeded || pin.Bytes.Length != Format.PageSize || pin.Bytes[Format.DataPage.Kind.Offset] != 0x02)
            {
                continue;
            }
            int rowCount = (int)Format.TableDef.RowCount.Read(pin.Bytes);
            lock (_externalRefreshGate)
            {
                _externalPreservedRowCounts.TryAdd(entry.Id, rowCount);
            }
        }
    }

    private bool DetectExternalOsWrite(SessionFile file, ref ulong diskExtent)
    {
        bool externalOsWrite = false;
        ulong fileExtentBytes;
        DateTime diskWriteUtc;
        if (!file.TryGetExtentAndLastWriteUtc(out fileExtentBytes, out diskWriteUtc))
        {
            fileExtentBytes = file.GetExtent();
            diskWriteUtc = default;
            try
            {
                if (file.FullPath.Length > 0)
                {
                    diskWriteUtc = File.GetLastWriteTimeUtc(file.FullPath);
                }
            }
            catch (IOException)
            {
            }
        }
        ulong fileExtentPages = fileExtentBytes / (ulong)Format.PageSize;
        if (fileExtentPages > diskExtent)
        {
            diskExtent = fileExtentPages;
            externalOsWrite = true;
        }

        DateTime knownLocal = file.LastLocalWriteUtc;
        if (_fileCoordinator is { } coord && coord.LastLocalWriteUtc > knownLocal)
        {
            knownLocal = coord.LastLocalWriteUtc;
        }

        DateTime lastObservedUtc;
        lock (_externalRefreshGate)
        {
            lastObservedUtc = _lastObservedDiskWriteUtc;
        }

        if (diskWriteUtc > knownLocal && diskWriteUtc > lastObservedUtc)
        {
            externalOsWrite = true;
        }

        byte[]? rentedPage0 = null;
        bool hasDiskPage0 = false;
        try
        {
            rentedPage0 = ArrayPool<byte>.Shared.Rent(Format.PageSize);
            Memory<byte> page0Memory = rentedPage0.AsMemory(0, Format.PageSize);
            if (externalOsWrite)
            {
                hasDiskPage0 = TryReadDiskPage0(file, page0Memory);
            }
            else if (DiskPage0Differs(file, page0Memory, out hasDiskPage0))
            {
                externalOsWrite = true;
            }

            lock (_externalRefreshGate)
            {
                if (diskWriteUtc > knownLocal && diskWriteUtc > _lastObservedDiskWriteUtc)
                {
                    _lastObservedDiskWriteUtc = diskWriteUtc;
                }
                else if (knownLocal > _lastObservedDiskWriteUtc)
                {
                    _lastObservedDiskWriteUtc = knownLocal;
                }
                if (externalOsWrite)
                {
                    if (hasDiskPage0)
                    {
                        byte[] adopted = page0Memory.Span.ToArray();
                        _lastObservedDiskPage0 = adopted;
                        TryAdoptExternalLargeFileSealLocked(adopted, diskExtent);
                    }
                    if (_firstPendingExternalOsTickMs == 0)
                    {
                        _firstPendingExternalOsTickMs = Environment.TickCount64;
                    }
                    if (_firstPendingExternalOsWriteUtc == default && diskWriteUtc != default)
                    {
                        _firstPendingExternalOsWriteUtc = diskWriteUtc;
                    }
                    _externalOsWriteEpoch++;
                    _refreshedExternalOsPages.Clear();
                }
            }
        }
        finally
        {
            if (rentedPage0 is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedPage0);
            }
        }
        return externalOsWrite;
    }

    private static bool ContainsPage(IReadOnlyCollection<ulong> pages, ulong target)
    {
        if (pages is ulong[] array)
        {
            return ContainsPage(array, target);
        }
        foreach (ulong p in pages)
        {
            if (p == target)
            {
                return true;
            }
        }
        return false;
    }

    private static bool ContainsPage(ulong[] pages, ulong target)
    {
        for (int i = 0; i < pages.Length; i++)
        {
            if (pages[i] == target)
            {
                return true;
            }
        }
        return false;
    }

    private static readonly ulong[] s_page01Filter = [0UL, 1UL];

    private bool DiskPage0Differs(SessionFile file, Memory<byte> page0Buffer, out bool readSucceeded)
    {
        readSucceeded = TryReadDiskPage0(file, page0Buffer);
        if (!readSucceeded)
        {
            return false;
        }
        ReadOnlySpan<byte> diskPage0 = page0Buffer.Span;
        bool hadObservedPage0;
        lock (_externalRefreshGate)
        {
            hadObservedPage0 = _lastObservedDiskPage0 is not null;
            if (hadObservedPage0 && _lastObservedDiskPage0.AsSpan().SequenceEqual(diskPage0))
            {
                return false;
            }
        }
        if (_fileCoordinator is { } coord && coord.TryCompareLastLocalPage0(diskPage0, out bool matchesLocal))
        {
            if (matchesLocal)
            {
                lock (_externalRefreshGate)
                {
                    _lastObservedDiskPage0 = diskPage0.ToArray();
                }
                return false;
            }
            return true;
        }
        if (hadObservedPage0)
        {
            return true;
        }
        using PinLeaseResult cached0 = Cache.PinLease(0);
        if (cached0.Succeeded && !cached0.Bytes.SequenceEqual(diskPage0))
        {
            return true;
        }
        lock (_externalRefreshGate)
        {
            _lastObservedDiskPage0 = diskPage0.ToArray();
        }
        return false;
    }

    /// <summary>Record a cross-engine lock conflict against <see cref="PageCache.LastConflictHolder"/> so pages written by that holder's commit invalidate our clean cache.</summary>
    public void RecordCrossEngineLockConflict()
    {
        if (Cache.LastConflictHolder is { } id)
        {
            _fileCoordinator?.RecordCrossEngineLockConflict(this, id);
        }
    }

    /// <summary>Notify the process-local coordinator that <paramref name="writerLocker"/> settled its outermost transaction (<c>CommitTrans</c>/<c>RollbackTrans</c>).</summary>
    public void NotifyTransactionSettled(LockerId writerLocker) =>
        _fileCoordinator?.ClearLockConflictWatchersForWriter(writerLocker);

    /// <summary>Notify the process-local coordinator that any transaction owned by this session settled (<c>CommitTrans</c>/<c>RollbackTrans</c>).</summary>
    public void NotifyTransactionSettled() =>
        _fileCoordinator?.ClearLockConflictWatchersForWriter(this);

    /// <summary>
    /// Evict clean cached pages invalidated by a conflicting lock holder's subsequent disk commit (BUG-SMP-026 for
    /// in-process cross-engine conflicts; <c>evidence/r-lock-3-4-txn/txn-local-xproc-same-page</c> <c>ff443b90ec.a1</c>
    /// calls b:18, b:40, b:118 and <c>evidence/r-lock-3-4-txn/txn-local-xproc-same-row</c> <c>c23d2fb770.a1</c> calls
    /// b:18, b:40 for cross-process OS <c>3260</c> conflicts), leaving all unrelated peer writes stale until
    /// <c>DBEngine.Idle(dbRefreshCache)</c> or <c>dbPageTimeout</c>.
    /// Re-queues any <see cref="ExternalInvalidationReceipt.SkippedActiveLoadPages"/> so active-load pages are never dropped (BUG-CRB-068).
    /// </summary>
    public void RefreshConflictInvalidatedPages()
    {
        ulong[] coordPages = [];
        ulong diskExtent = _extentPages;
        if (_fileCoordinator is { } coordinator)
        {
            coordPages = coordinator.TakeConflictInvalidatedPages(this, out ulong coordExtent);
            ulong knownCoordExtent = Math.Max(coordExtent, coordinator.DiskExtentPages);
            if (knownCoordExtent > diskExtent)
            {
                diskExtent = knownCoordExtent;
            }
        }

        ulong[] externalConflictPages = TakeExternalConflictPages();
        if (externalConflictPages.Length > 0 && _file is { } file && !Exclusive)
        {
            DetectExternalOsWrite(file, ref diskExtent);
        }

        if (diskExtent > _extentPages)
        {
            _extentPages = diskExtent;
            Cache.NoteExtent(diskExtent);
            _relationshipContext = null;
        }

        if (coordPages.Length == 0 && externalConflictPages.Length == 0)
        {
            return;
        }

        IReadOnlyCollection<ulong> pagesToRefresh;
        if (externalConflictPages.Length == 0)
        {
            pagesToRefresh = coordPages;
        }
        else
        {
            var refreshSet = new HashSet<ulong>(coordPages.Length + externalConflictPages.Length + 1) { 0UL };
            foreach (ulong p in coordPages)
            {
                refreshSet.Add(p);
            }
            foreach (ulong p in externalConflictPages)
            {
                refreshSet.Add(p);
            }
            pagesToRefresh = refreshSet;
        }

        ExternalInvalidationReceipt receipt = Cache.RefreshFromFile(pagesToRefresh);
        if (receipt.SessionClosed)
        {
            return;
        }
        if (receipt.SkippedActiveLoadPages.Count > 0)
        {
            if (_fileCoordinator is { } reqCoord && coordPages.Length > 0)
            {
                List<ulong>? skippedCoord = null;
                foreach (ulong skipped in receipt.SkippedActiveLoadPages)
                {
                    if (ContainsPage(coordPages, skipped))
                    {
                        (skippedCoord ??= []).Add(skipped);
                    }
                }
                if (skippedCoord is not null)
                {
                    reqCoord.RequeueConflictInvalidatedPages(this, skippedCoord, Math.Max(diskExtent, _extentPages));
                }
            }
            if (externalConflictPages.Length > 0)
            {
                RequeueSkippedExternalConflictPages(externalConflictPages, receipt.SkippedActiveLoadPages);
            }
        }
        RetireEditContextsForPages(receipt.InvalidatedPages);
    }

    /// <summary>
    /// Refresh page 0 (commit counters) and any externally modified pages before a publication or DDL write so this
    /// session does not clobber another in-process session's committed page-0 slot or page bytes.
    /// </summary>
    public void RefreshBeforeWrite(bool allPages = false)
    {
        Cache.LastConflictHolder = null;
        if (_fileCoordinator is null)
        {
            return;
        }
        if (allPages)
        {
            RefreshExternallyModifiedPages(filterPages: null);
        }
        else
        {
            RefreshExternallyModifiedPages(filterPages: s_page01Filter);
        }
    }

    /// <summary>
    /// Whether <paramref name="context"/> is still the active (non-retired) <see cref="TableEditContext"/> cached
    /// for <paramref name="tableId"/> on this session.
    /// </summary>
    public bool IsCurrentEditContext(int tableId, TableEditContext context) =>
        _editContexts is not null
        && _editContexts.TryGetValue(tableId, out TableEditContext? current)
        && ReferenceEquals(current, context);

    /// <summary>
    /// Refresh page 0/1 and, when not already modified in an active transaction overlay, the TableDef segment chain of
    /// <paramref name="targetTableName"/> before <c>Recordset.AddNew</c> so an already-open cursor sees a peer's
    /// committed AutoNumber counter advance without refreshing unrelated tables or data pages prematurely
    /// (<c>evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb</c> <c>1e75b79cd3.a1</c>
    /// calls a:1020-1035, b:10-12).
    /// </summary>
    public void RefreshTableDefBeforeAddNew(string? targetTableName, TransactionCoordinator? transactions = null)
    {
        Cache.LastConflictHolder = null;
        if (_fileCoordinator is null)
        {
            return;
        }
        RefreshExternallyModifiedPages(filterPages: s_page01Filter);
        if (!_fileCoordinator.HasPendingExternallyModifiedPages(this)
            && (Exclusive || _file is null || !TrySnapshotPendingExternalRefreshEpoch(out _)))
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(targetTableName)
            || Catalog.LocalTables(Format).FirstOrDefault(e => CatalogRelationshipContext.NamesEqual(e.Name, targetTableName)) is not { } entry)
        {
            return;
        }
        PrivateOverlay? overlay = transactions?.OverlayOf(Cache);
        if (overlay is not null && overlay.PrivateImage((ulong)(uint)entry.Id) is not null)
        {
            return;
        }
        RefreshTableDefChain((uint)entry.Id);
    }

    /// <summary>
    /// Refresh page 0/1 and the pages belonging to <paramref name="targetTableName"/> (its TableDef segment chain,
    /// usage maps, data pages, physical index pages, and Memo/OLE <see cref="TableDefinition.LongValueMaps"/>) before a
    /// targeted DML write, leaving unrelated tables' cached pages stale. Retires cached <see cref="TableEditContext"/>
    /// for <paramref name="targetTableName"/> whenever its TableDef segment chain or map/index pages changed so
    /// <see cref="AutoNumberCounter"/> and index/LVAL metadata rebind cleanly without discarding in-memory AutoNumber
    /// counters on unrelated-table extent growth (BUG-CRB-068).
    /// </summary>
    public void RefreshTableBeforeWrite(string? targetTableName) =>
        RefreshTablePagesBeforeWrite(targetTableName, targetDataPages: null, refreshExternalDataPages: true, retireEditContext: true);

    /// <summary>
    /// Refresh page 0/1, metadata, usage-map, index, LVAL, and either all owned/free data pages (when
    /// <paramref name="refreshExternalDataPages"/> is true) or only the specific <paramref name="targetDataPages"/>
    /// (when <paramref name="refreshExternalDataPages"/> is false) of <paramref name="targetTableName"/>.
    /// When <paramref name="refreshExternalDataPages"/> is false, unrelated cached data pages of the table stay stale
    /// within <c>dbPageTimeout</c>
    /// (<c>evidence/r-lock-3-4-txn/txn-local-xproc-far-row</c> <c>e904f2552d.a1</c> calls b:19, b:41;
    /// <c>evidence/r-lock-3-4-txn/write-timing-optimistic-seechanges</c> <c>234b7b14d3.a1</c> call 15).
    /// </summary>
    public void RefreshTablePagesBeforeWrite(
        string? targetTableName,
        IReadOnlyCollection<ulong>? targetDataPages,
        bool refreshExternalDataPages,
        bool retireEditContext)
    {
        Cache.LastConflictHolder = null;
        if (_fileCoordinator is null)
        {
            return;
        }
        RefreshExternallyModifiedPages(filterPages: s_page01Filter);
        // O(1) idle fast path (Wave 7: COM-02/ISAM-02): after refreshing pages 0/1 (which also runs
        // DetectExternalOsWrite and syncs DiskExtentPages), if neither the in-process coordinator nor
        // the external-OS watcher has any pending modified pages, skip enumerating table/index/LVAL usage maps.
        if (!_fileCoordinator.HasPendingExternallyModifiedPages(this)
            && (Exclusive || _file is null || !TrySnapshotPendingExternalRefreshEpoch(out _)))
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(targetTableName)
            || Catalog.LocalTables(Format).FirstOrDefault(e => CatalogRelationshipContext.NamesEqual(e.Name, targetTableName)) is not { } entry)
        {
            return;
        }
        // Walk and refresh the full TableDef continuation chain BEFORE decoding Definition(entry) so multi-segment
        // TableDefs never decode a fresh first segment concatenated with stale continuation segments (BUG-CRB-068).
        bool refreshedTableDef = RefreshTableDefChain((uint)entry.Id);
        if (Definition(entry, out _) is not { } table)
        {
            if (retireEditContext && refreshedTableDef)
            {
                RetireEditContext(entry.Id);
            }
            return;
        }
        var tablePages = CollectTableMetadataPages(table);
        bool refreshedTableMeta = RefreshExternallyModifiedPages(tablePages);

        var source = new PageSource(Cache);
        var indirectBitmapPages = new HashSet<ulong>();
        CollectUsageMapBitmapPages(source, table.OwnedMap, indirectBitmapPages);
        CollectUsageMapBitmapPages(source, table.FreeMap, indirectBitmapPages);
        foreach (PhysicalIndex ix in table.PhysicalIndexes)
        {
            if (ix.OwnedMap.Page != 0)
            {
                CollectUsageMapBitmapPages(source, ix.OwnedMap, indirectBitmapPages);
            }
        }
        foreach (LvalColumnMapSpec lm in table.LongValueMaps)
        {
            if (lm.OwnedMap.Page != 0)
            {
                CollectUsageMapBitmapPages(source, lm.OwnedMap, indirectBitmapPages);
            }
            if (lm.FreeMap.Page != 0)
            {
                CollectUsageMapBitmapPages(source, lm.FreeMap, indirectBitmapPages);
            }
        }
        if (indirectBitmapPages.Count > 0 && RefreshExternallyModifiedPages(indirectBitmapPages))
        {
            refreshedTableMeta = true;
        }

        // A-04 §6.6 (O1, P16): scan resident clean cache frames via RefreshCleanFramesMatching + validated O(1)
        // MapDeclaration.ContainsPage instead of materializing multi-million-page HashSets.
        var indexAndLvalMaps = new List<ValidatedMapDeclaration>();
        foreach (PhysicalIndex ix in table.PhysicalIndexes)
        {
            if (ix.OwnedMap.Page != 0 && UsageMaps.ReadValidated(source, Format, ix.OwnedMap, PageCount, out _) is { } ixDecl)
            {
                indexAndLvalMaps.Add(ixDecl);
            }
        }
        foreach (LvalColumnMapSpec lm in table.LongValueMaps)
        {
            if (lm.OwnedMap.Page != 0 && UsageMaps.ReadValidated(source, Format, lm.OwnedMap, PageCount, out _) is { } lmOwnDecl)
            {
                indexAndLvalMaps.Add(lmOwnDecl);
            }
            if (lm.FreeMap.Page != 0 && UsageMaps.ReadValidated(source, Format, lm.FreeMap, PageCount, out _) is { } lmFreeDecl)
            {
                indexAndLvalMaps.Add(lmFreeDecl);
            }
        }
        if (indexAndLvalMaps.Count > 0)
        {
            RefreshExternallyModifiedPagesMatchingMaps(source, indexAndLvalMaps);
        }

        if (refreshExternalDataPages)
        {
            var dataMaps = new List<ValidatedMapDeclaration>(2);
            if (table.OwnedMap.Page != 0 && UsageMaps.ReadValidated(source, Format, table.OwnedMap, PageCount, out _) is { } ownDecl)
            {
                dataMaps.Add(ownDecl);
            }
            if (table.FreeMap.Page != 0 && UsageMaps.ReadValidated(source, Format, table.FreeMap, PageCount, out _) is { } freeDecl)
            {
                dataMaps.Add(freeDecl);
            }
            if (dataMaps.Count > 0)
            {
                RefreshExternallyModifiedPagesMatchingMaps(source, dataMaps);
            }
        }
        else if (targetDataPages is { Count: > 0 })
        {
            RefreshExternallyModifiedPages(targetDataPages);
        }

        if (retireEditContext && (refreshedTableDef || refreshedTableMeta))
        {
            RetireEditContext(entry.Id);
        }
    }

    private void RefreshExternallyModifiedPagesMatchingMaps(PageSource source, List<ValidatedMapDeclaration> maps)
    {
        bool MatchesAny(uint page)
        {
            for (int i = 0; i < maps.Count; i++)
            {
                if (maps[i].ContainsPage(source, Format, page, out _, out _))
                {
                    return true;
                }
            }
            return false;
        }

        ulong diskExtent = _extentPages;
        ulong[] coordMatched = [];
        bool coordFullPending = false;
        if (_fileCoordinator is { } coordinator)
        {
            coordMatched = coordinator.TakeExternallyModifiedPagesMatching(this, MatchesAny, out ulong coordExtent, out coordFullPending);
            ulong knownCoordExtent = Math.Max(coordExtent, coordinator.DiskExtentPages);
            if (knownCoordExtent > diskExtent)
            {
                diskExtent = knownCoordExtent;
            }
        }
        if (diskExtent > _extentPages)
        {
            _extentPages = diskExtent;
            Cache.NoteExtent(diskExtent);
            _relationshipContext = null;
        }

        long refreshEpoch = 0;
        bool hasPendingExternal = !Exclusive
            && _file is not null
            && TrySnapshotPendingExternalRefreshEpoch(out refreshEpoch);

        if (hasPendingExternal || coordFullPending)
        {
            ExternalInvalidationReceipt receipt = Cache.RefreshCleanFramesMatching(page =>
            {
                if (coordMatched.Length > 0 && ContainsPage(coordMatched, page))
                {
                    return true;
                }
                if (!MatchesAny(page))
                {
                    return false;
                }
                if (coordFullPending)
                {
                    return true;
                }
                lock (_externalRefreshGate)
                {
                    return _externalOsWriteEpoch != refreshEpoch || !_refreshedExternalOsPages.Contains(page);
                }
            });
            if (receipt.SessionClosed)
            {
                return;
            }
            if (hasPendingExternal && receipt.InvalidatedPages.Count > 0)
            {
                MarkTargetedExternalPagesRefreshed(receipt.InvalidatedPages, receipt.SkippedActiveLoadPages, refreshEpoch);
            }
            if (receipt.InvalidatedPages.Count > 0)
            {
                lock (_nativeLockGate)
                {
                    if (_externalConflictPages.Count > 0)
                    {
                        foreach (ulong p in receipt.InvalidatedPages)
                        {
                            _externalConflictPages.Remove(p);
                        }
                    }
                }
                RetireEditContextsForPages(receipt.InvalidatedPages);
            }
            RequeueSkippedPages(receipt.SkippedActiveLoadPages, clearedConflictPages: null, Math.Max(diskExtent, _extentPages));
            return;
        }

        if (coordMatched.Length == 0)
        {
            return;
        }
        ExternalInvalidationReceipt coordReceipt = Cache.RefreshFromFile(coordMatched);
        if (coordReceipt.SessionClosed)
        {
            return;
        }
        RequeueSkippedPages(coordReceipt.SkippedActiveLoadPages, clearedConflictPages: null, Math.Max(diskExtent, _extentPages));
        RetireEditContextsForPages(coordReceipt.InvalidatedPages);
    }

    /// <summary>Collect the owned data pages currently listed in <paramref name="table"/>'s usage map.</summary>
    public HashSet<ulong> CollectTableDataPages(TableDefinition table)
    {
        var pages = new HashSet<ulong>();
        var source = new PageSource(Cache);
        AddUsageMapPages(source, table.OwnedMap, pages);
        return pages;
    }

    /// <summary>
    /// Whether another in-process session has written <c>MSysObjects</c> catalog pages that this session has not
    /// refreshed yet (used to refuse DDL on a stale catalog rather than clobbering disk catalog pages).
    /// </summary>
    public bool HasPendingExternalCatalogWrites()
    {
        if (_fileCoordinator is null || !_fileCoordinator.HasAnyPendingExternalPages(this))
        {
            return false;
        }
        var catalogPages = new HashSet<ulong> { 2UL };
        if (Catalog.LocalTables(Format).FirstOrDefault(e => e.Id == 2) is { } sysObjects && Definition(sysObjects, out _) is { } table)
        {
            catalogPages.Add(table.FirstPage);
            catalogPages.Add(table.OwnedMap.Page);
            catalogPages.Add(table.FreeMap.Page);
            var source = new PageSource(Cache);
            if (UsageMaps.Pages(source, Format, table.OwnedMap, PageCount, out _) is { } owned)
            {
                foreach (uint p in owned)
                {
                    catalogPages.Add(p);
                }
            }
            foreach (PhysicalIndex ix in table.PhysicalIndexes)
            {
                if (ix.RootPage != 0)
                {
                    catalogPages.Add(ix.RootPage);
                }
                if (ix.OwnedMap.Page != 0)
                {
                    catalogPages.Add(ix.OwnedMap.Page);
                    if (UsageMaps.Pages(source, Format, ix.OwnedMap, PageCount, out _) is { } ixOwned)
                    {
                        foreach (uint p in ixOwned)
                        {
                            catalogPages.Add(p);
                        }
                    }
                }
            }
        }
        return _fileCoordinator.HasPendingExternalPages(this, catalogPages);
    }

    /// <summary>Whether another in-process session has dropped local table <paramref name="tableName"/> since this session last refreshed its catalog.</summary>
    public bool IsTableExternallyDropped(string tableName) =>
        _fileCoordinator is not null && _fileCoordinator.IsTableExternallyDropped(this, tableName);

    /// <summary>
    /// Reload the catalog snapshot from this session's current <see cref="Cache"/> (without forcing a disk refresh
    /// unless <see cref="RefreshExternallyModifiedPages"/> was called first, matching <c>vis-cross-ddl</c> where
    /// <c>TableDefs.Refresh</c> alone sees stale cached catalog pages until <c>DBEngine.Idle(dbRefreshCache)</c>).
    /// </summary>
    public string? ReloadCatalogFromCache(Func<string, bool> isTableHeld, Action? onCatalogReloaded = null)
    {
        if (CatalogBootstrap.Open(Cache, Format, PageCount, out CatalogFailure? failure, readProperties: true) is not { } catalog)
        {
            return "the catalog cannot be read after refresh: " + failure;
        }
        Catalog = catalog;
        ExpressionPrograms.InvalidateSchema();
        PlanCache.InvalidateSchema();
        _fileCoordinator?.ClearExternallyDroppedTables(this);
        _queries = null;
        _queriesFailure = null;
        _relationships = null;
        _checkConstraints = null;
        _relationshipContext = null;
        try
        {
            onCatalogReloaded?.Invoke();
        }
        finally
        {
            InvalidateEditContexts(isTableHeld);
        }
        return null;
    }

    /// <summary>A catalog table's decoded TableDef, read through the cache (null with the reason when it cannot be read).</summary>
    public TableDefinition? Definition(CatalogEntry entry, out string? failure) =>
        DecodeTableDefinition(new PageSource(Cache), Format, entry, () => Blob(entry, out _), out failure);

    /// <summary>Shared TableDef decoder + calculated-column binder over an arbitrary <see cref="PageSource"/> (base cache or uncommitted overlay).</summary>
    public static TableDefinition? DecodeTableDefinition(
        PageSource source,
        FormatDescriptor format,
        CatalogEntry entry,
        Func<PropertyBlob?> readBlob,
        out string? failure)
    {
        TableDefSegmentView? view = TableDefSegmentView.Open((uint)entry.Id, p =>
        {
            using PagePin? pin = source.Pin(p).Pin;
            return pin is null ? null : Copy(pin);
        }, format, 64, out failure);
        TableDefinition? table = view is null ? null : TableDefDecoder.Decode(view, (uint)entry.Id, format, out failure);
        // A calculated column reads by its ResultType property (II-04 §5.6, CAT-P); an unreadable blob leaves it unbound.
        return table is null || !table.Columns.Any(c => ScalarCodecs.IsCalculated(c, format.Payload))
            ? table
            : ScalarCodecs.BindCalculatedResults(table, readBlob(), format.Payload);
    }

    /// <summary>A catalog object's MR2 property blob (CAT-P), or null when it stores none; a blob that does not frame is a failure.</summary>
    public PropertyBlob? Blob(CatalogEntry entry, out string? failure)
    {
        failure = null;
        return entry.Properties is { Length: > 0 } raw ? PropertyBlob.Read(raw, out failure) : null;
    }

    /// <summary>
    /// Resolve the DAO <c>DataTypeEnum</c> (<c>101</c> <c>dbAttachment</c> or <c>102..109</c> <c>dbComplex*</c>) for a
    /// <see cref="NativeTypes.Complex"/> column on <paramref name="tableId"/> via <c>MSysComplexColumns</c> and
    /// <c>MSysComplexType_*</c> (BUG-HRV-005), returning null when catalog metadata is absent or unmapped.
    /// </summary>
    public int? ResolveComplexColumnDaoType(int tableId, string columnName, PrivateOverlay? overlay = null) =>
        ResolveComplexColumnDaoType(
            Cache,
            Format,
            Catalog,
            overlay is null ? PageCount : PageAllocator.ExtentOf(Cache, PageCount, overlay),
            tableId,
            columnName,
            overlay);

    public static int? ResolveComplexColumnDaoType(
        PageCache cache,
        FormatDescriptor format,
        CatalogSnapshot catalog,
        ulong pageCount,
        int tableId,
        string columnName,
        PrivateOverlay? overlay = null)
    {
        IReadOnlyList<ComplexColumnInfo>? infos = ComplexColumnsCatalog.ReadForTable(
            cache,
            format,
            catalog,
            pageCount,
            tableId,
            out _,
            overlay);
        ComplexColumnInfo? info = infos?.FirstOrDefault(i => string.Equals(i.ColumnName, columnName, StringComparison.OrdinalIgnoreCase));
        if (info is null)
        {
            return null;
        }
        if (info.DaoComplexType is int known)
        {
            return known;
        }
        string? typeTableName = catalog.Entries.FirstOrDefault(e => e.Id == info.ComplexTypeObjectId)?.Name;
        return typeTableName switch
        {
            "MSysComplexType_Attachment" => 101,
            "MSysComplexType_UnsignedByte" => 102,
            "MSysComplexType_Short" => 103,
            "MSysComplexType_Long" => 104,
            "MSysComplexType_Currency" => 105,
            "MSysComplexType_IEEESingle" => 106,
            "MSysComplexType_IEEEDouble" => 107,
            "MSysComplexType_GUID" => 108,
            "MSysComplexType_Text" => 109,
            _ => null,
        };
    }

    /// <summary>MSysRelationships, read once per session at first use; null with the reason when it cannot be read.</summary>
    public IReadOnlyList<Relationship>? Relationships(out string? failure)
    {
        failure = null;
        if (_relationships is null)
        {
            _relationships = RelationshipCatalog.Read(Cache, Format, Catalog, PageCount, out failure);
            if (_relationships is null)
            {
                failure = "MSysRelationships cannot be read: " + failure;
            }
        }
        return _relationships;
    }

    /// <summary>MSysObjects Type 9 SQL CHECK constraints, read once per session at first use (or on demand over <paramref name="overlay"/>); null with the reason when unreadable.</summary>
    public IReadOnlyList<CheckConstraintCatalogEntry>? CheckConstraints(
        out string? failure,
        PrivateOverlay? overlay = null,
        CatalogSnapshot? catalog = null,
        ulong? pageCount = null)
    {
        failure = null;
        if (overlay is not null || catalog is not null || pageCount is not null)
        {
            ulong extent = pageCount ?? (overlay is null ? PageCount : PageAllocator.ExtentOf(Cache, PageCount, overlay));
            IReadOnlyList<CheckConstraintCatalogEntry>? read = CheckConstraintCatalog.Read(Cache, Format, catalog ?? Catalog, extent, out failure, overlay);
            if (read is null)
            {
                failure = "MSysObjects CHECK constraints cannot be read: " + failure;
            }
            return read;
        }
        if (_checkConstraints is null)
        {
            _checkConstraints = CheckConstraintCatalog.Read(Cache, Format, Catalog, PageCount, out failure);
            if (_checkConstraints is null)
            {
                failure = "MSysObjects CHECK constraints cannot be read: " + failure;
            }
        }
        return _checkConstraints;
    }

    /// <summary>
    /// The shared edit state of a table of this session (II-07 §14; W-05/edit-frames, W-05/fk-cascades): its
    /// <see cref="MutationSemantics"/> compiled once from the TableDef, its stored property blob, and its
    /// <c>MSysObjects</c> <c>Type = 9</c> CHECK constraints through <see cref="ExpressionRuleBinder"/>, its AutoNumber
    /// counter, the unique probe over its stored trees, and the catalog-backed referential integrity probe when
    /// <c>MSysRelationships</c> names it.
    /// </summary>
    public TableEditContext? EditContext(CatalogEntry entry, out string? failure)
    {
        failure = null;
        if ((_editContexts ??= []).TryGetValue(entry.Id, out TableEditContext? known))
        {
            return known;
        }
        if (Definition(entry, out failure) is not { } table)
        {
            return null;
        }
        PropertyBlob? blob = Blob(entry, out failure);
        if (failure is not null)
        {
            return null;
        }
        if (Relationships(out failure) is not { } relationships)
        {
            return null;
        }
        if (CheckConstraints(out failure) is not { } checkConstraints)
        {
            return null;
        }
        // The text compare and session LCID (R-EXPR-1 EXPR-LOCALE: user default, never the thread's), as Find binds its criteria.
        _ruleBinder ??= new ExpressionRuleBinder(CreateExpressionContext(ExpressionUse.Query));
        var semantics = MutationSemantics.Compile(
            entry.Name,
            table,
            blob,
            _ruleBinder,
            Format.IndexDescriptor,
            CheckConstraintCatalog.ForTable(checkConstraints, entry.Name));
        try
        {
            _relationshipContext ??= new CatalogRelationshipContext(Cache, Format, relationships, PageCount, ResolveEditContextByName);
            IRelationshipProbe? relProbe = _relationshipContext.ForTable(entry.Name, table);
            // The table's footprints over this session's cache: the local lock manager and the physical compiler (W-05/local-lockers-rebase, W-05/same-width-mutation, W-05/growth-structural-closure).
            var context = new TableEditContext(semantics, new StoredUniqueProbe(Cache, Format, table, PageCount), SessionLocale.Lcid, relProbe is not null, new TableFootprints(Cache, Format, table, PageCount), relProbe);
            if (semantics.HasAppendOnlyColumns)
            {
                IMutationRuleBinder binder = _ruleBinder;
                int tableId = entry.Id;
                context.AfterRowMutation = (ws, kind, newVals, oldVals) =>
                    ComplexVersionHistory.RecordIfNeeded(Cache, Format, Catalog, PageCount, SessionLocale.Lcid, semantics, tableId, binder, ws, kind, newVals, oldVals);
            }
            _onEditContextCreated?.Invoke(context, entry, table);
            _editContexts.Add(entry.Id, context);
            return context;
        }
        catch
        {
            semantics.Dispose();
            throw;
        }
    }

    private TableEditContext? ResolveEditContextByName(string tableName)
    {
        CatalogEntry? entry = Catalog.LocalTables(Format).FirstOrDefault(e => CatalogRelationshipContext.NamesEqual(e.Name, tableName));
        return entry is null ? null : EditContext(entry, out _);
    }

    /// <summary>
    /// A SchemaWriter over this session's cache, catalog, extent, and optional transaction <paramref name="overlay"/>,
    /// the one route of TableDefs.Append and SQL DDL (W-07/native-metadata-write). Null with the reason when a prior
    /// catalog reload failed.
    /// </summary>
    public SchemaWriter? OpenSchemaWriter(
        out string? failure,
        PrivateOverlay? overlay = null,
        CatalogSnapshot? catalog = null,
        ulong? pageCount = null)
    {
        if (_schemaFailure is { } stale)
        {
            failure = stale;
            return null;
        }
        failure = null;
        ulong extent = pageCount ?? (overlay is null ? PageCount : PageAllocator.ExtentOf(Cache, PageCount, overlay));
        return new SchemaWriter(Cache, Format, catalog ?? Catalog, extent, Header.SortOrder, overlay);
    }

    /// <summary>
    /// Re-evaluate <see cref="LargeFileAdmission"/> from Page 0, current <see cref="PageCount"/>, and committed
    /// <see cref="Catalog"/> (<c>MSysDb.LvProp("CalcDbLargeFile")</c>) and synchronize <see cref="ExtentPolicy"/>.
    /// </summary>
    public void RefreshLargeFileAdmission()
    {
        LargeFileAdmissionDecision decision = EvaluateLargeFileAdmission(Cache, Format, Catalog, PageCount);
        if (decision.Profile is not null)
        {
            Profile = decision.Profile;
        }
        LargeFileAdmission = decision;
        SyncExtentPolicyFromAdmission(decision, Format);
    }

    /// <summary>
    /// Execute the monotonic two-phase <c>LargeCapable -&gt; LargeActive</c> Page 0 seal transition
    /// (<see cref="LargeFileSealStateMachine"/>, A-04 §4.3, <c>D-LARGE-3</c>, <c>Astra C1</c>, <c>Astra C2</c>)
    /// on this live session. Acquires <c>0x6000_0003</c> on the companion lock file (when shared), upgrades the OS
    /// database handle to <see cref="Admission.Exclusive"/> (<c>FILE_SHARE_NONE</c>), re-verifies file identity,
    /// writes &amp; flushes Page 0 bit <c>0x80</c> alone, reopens shared access, and rebases <see cref="Cache"/>,
    /// <see cref="Profile"/>, <see cref="Header"/>, <see cref="LargeFileAdmission"/>, and <see cref="ExtentPolicy"/>.
    /// Returns <see cref="LargeFileSealOutcomeKind.ExclusiveDenied"/> (<c>DAO 3704</c>) with 0 bytes written if any
    /// peer holds the database open.
    /// </summary>
    public LargeFileSealOutcome TrySealLargeFileMode(bool allowUnsealedOversizedRecoverySeal = false)
    {
        NativeGrant? sealMutex = null;
        INativeRangeAdapter? mutexAdapter = null;
        if (!Exclusive)
        {
            lock (_nativeLockGate)
            {
                if (_nativeLocks is { } adapter)
                {
                    NativeRangeAcquireResult res = adapter.Acquire(CreateLockFileRequest(
                        CompanionLockOffsets.LargeFileSealMutexOffset,
                        1UL,
                        NativeLockMode.Exclusive));
                    if (res.Granted && res.Grant is not null)
                    {
                        sealMutex = res.Grant;
                        mutexAdapter = adapter;
                    }
                    else
                    {
                        return new LargeFileSealOutcome(
                            LargeFileSealOutcomeKind.ExclusiveDenied,
                            LargeFileSealState.AbortedBeforeSeal,
                            Page0SealDurablyFlushed: false,
                            RequiresQuarantine: false,
                            new MutationError(MutationError.ExclusiveAccessRequired, MutationErrorSource.Database),
                            "Another CalcDb session currently holds the Phase 1 Page 0 seal coordination mutex (0x6000_0003).",
                            [LargeFileSealState.Idle, LargeFileSealState.AcquiringExclusive, LargeFileSealState.AbortedBeforeSeal]);
                    }
                }
            }
        }

        try
        {
            var ops = new SessionLargeFileSealOperations(this);
            var sm = new LargeFileSealStateMachine(Format);
            LargeFileSealOutcome outcome = sm.Execute(ops, allowUnsealedOversizedRecoverySeal);
            // Gate 4 Finding #3: quarantine and close ordinary PageCache admission whenever seal flush durability
            // is uncertain, post-seal reopen/rebase failed, or the underlying SessionFile handle was poisoned.
            if (outcome.RequiresQuarantine
                || outcome.Kind is LargeFileSealOutcomeKind.SharedReopenFailedAfterSeal or LargeFileSealOutcomeKind.RebaseFailedAfterSeal
                || _file is { IsPoisoned: true })
            {
                QuarantineUnresolvedRecovery(
                    outcome.Detail
                    ?? "Page 0 Large-File Mode seal left the session handle poisoned or in an unresolved recovery state.");
            }
            return outcome;
        }
        finally
        {
            if (sealMutex is not null && mutexAdapter is not null)
            {
                mutexAdapter.Release(sealMutex);
            }
        }
    }

    /// <summary>
    /// Automatic <c>LargeCapable -&gt; LargeActive</c> Phase 1 Page 0 seal on <c>DAO 3049</c>
    /// (<see cref="Edit.MutationError.DatabaseSizeLimit"/>) crossing (<c>A-04 §4.3</c>, <c>PRD-v1.2-04</c>,
    /// <c>T-LARGE-04</c>, <c>T-LARGE-11</c>, <c>T-LARGE-18</c>). Returns <see langword="null"/> unless this session is
    /// strictly in <see cref="LargeFileState.LargeCapable"/> (never triggers on <c>Standard</c>, Jet 4 MDB, already
    /// <c>LargeActive</c>, or <c>UnsealedOversizedRecovery</c>).
    /// </summary>
    public LargeFileSealOutcome? TryAutoSealLargeFileMode(PageCache cache)
    {
        if (!ReferenceEquals(cache, Cache)
            || ReadOnly
            || !Profile.IsAce
            || Profile.IsLargeFileSealed
            || LargeFileState != LargeFileState.LargeCapable)
        {
            return null;
        }
        return TrySealLargeFileMode(allowUnsealedOversizedRecoverySeal: false);
    }

    /// <summary>
    /// Execute a DML/DDL compilation or publication action with one-shot automatic
    /// <c>LargeCapable -&gt; LargeActive</c> Page 0 seal retry when the first attempt fails strictly with
    /// <see cref="Edit.MutationError.DatabaseSizeLimit"/> (<c>DAO 3049</c>; <c>A-04 §4.3</c>).
    /// </summary>
    public T ExecuteWithAutoSealRetry<T>(
        Func<T> action,
        Func<T, MutationError?> getError,
        Func<MutationError?, string?, T> onSealFailure)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(getError);
        ArgumentNullException.ThrowIfNull(onSealFailure);

        T result = action();
        if (getError(result) is { Number: MutationError.DatabaseSizeLimit } sizeLimitErr)
        {
            LargeFileSealOutcome? seal = TryAutoSealLargeFileMode(Cache);
            if (seal is { Succeeded: true })
            {
                return action();
            }
            if (seal is not null && seal.Kind != LargeFileSealOutcomeKind.NotEligible)
            {
                MutationError? sealErr = seal.Kind == LargeFileSealOutcomeKind.ExclusiveDenied
                    ? new MutationError(MutationError.ExclusiveAccessRequired, sizeLimitErr.Source)
                    : (!seal.RequiresQuarantine && seal.Error is { } concreteErr
                        ? concreteErr with { Source = sizeLimitErr.Source }
                        : null);
                return onSealFailure(sealErr, seal.Detail ?? $"Large-File Mode Phase 1 Page 0 seal failed ({seal.Kind}).");
            }
        }
        return result;
    }

    private static LargeFileAdmissionDecision EvaluateLargeFileAdmission(
        PageCache cache,
        FormatDescriptor format,
        CatalogSnapshot catalog,
        ulong pageCount)
    {
        using PagePin? pin0 = cache.Pin(0).Pin;
        if (pin0 is null)
        {
            return new LargeFileAdmissionDecision(
                LargeFileState.Standard,
                null,
                ProfileRefusal.TooShort,
                AllowsSharedReadWrite: false,
                AllowsReadOnlyInspection: false,
                AllowsExclusiveRecoveryAndSeal: false,
                EffectiveMaxPages: 0,
                FailureDetail: "Page 0 could not be read from cache.");
        }
        bool hasLargeProp = LargeFileProperty.TryRead(catalog, new PageSource(cache), format, out bool? enabled, out _)
            && enabled == true;
        return LargeFileAdmissionPolicy.Evaluate(pin0.Bytes, pageCount, hasLargeProp, format);
    }

    private void SyncExtentPolicyFromAdmission(LargeFileAdmissionDecision decision, FormatDescriptor format)
    {
        ulong targetBytes = decision.State is LargeFileState.LargeActive or LargeFileState.UnsealedOversizedRecovery
            ? LargeFileMode.LargeFileMaxExtentBytes
            : Math.Max(LargeFileMode.StandardMaxExtentBytes, decision.EffectiveMaxPages * (ulong)format.PageSize);
        if (targetBytes > ExtentPolicy.CurrentMaxExtentBytes || decision.State == LargeFileState.Standard)
        {
            ExtentPolicy.CurrentMaxExtentBytes = targetBytes;
        }
    }

    private void TryAdoptExternalLargeFileSealLocked(byte[] diskPage0, ulong diskExtentPages)
    {
        if (ProfileSelector.Select(diskPage0, out FileProfile? updatedProfile, Format) == ProfileRefusal.None
            && updatedProfile is { IsAce: true }
            && (updatedProfile.IsLargeFileSealed != Profile.IsLargeFileSealed || diskExtentPages > LargeFileMode.StandardMaxPages))
        {
            Profile = updatedProfile;
            if (DatabaseHeader.TryDecode(diskPage0, Format, out DatabaseHeader? updatedHeader, out _) && updatedHeader is not null)
            {
                Header = updatedHeader;
            }
            bool hadProp = LargeFileAdmission.State == LargeFileState.LargeCapable
                || (LargeFileAdmission.State == LargeFileState.LargeActive && !LargeFileAdmission.MissingLargeFileProperty);
            LargeFileAdmission = LargeFileAdmissionPolicy.Evaluate(diskPage0, Math.Max(_extentPages, diskExtentPages), hadProp, Format);
            SyncExtentPolicyFromAdmission(LargeFileAdmission, Format);
        }
    }

    private sealed class SessionLargeFileSealOperations(ComDatabaseSession session) : ILargeFileSealOperations
    {
        private byte[]? _preSealDiskPage0;
        private byte[]? _sealedPage0;
        private ulong _verifiedExtentPages;
        private bool _verifiedHasLargeProp;
        private bool _swappedFromShared;

        public bool TryQuiesce(out FileIdentity baselineIdentity, out string? failure)
        {
            if (session._recoveryQuarantineReason is { } quarantine)
            {
                baselineIdentity = new FileIdentity(string.Empty, string.Empty, "none");
                failure = quarantine;
                return false;
            }
            if (session._file is not { } file)
            {
                baselineIdentity = new FileIdentity(string.Empty, string.Empty, "none");
                failure = $"The {session._ownerLabel} is closed.";
                return false;
            }
            if (session.ReadOnly)
            {
                baselineIdentity = new FileIdentity(string.Empty, string.Empty, "none");
                failure = $"Cannot seal a read-only {session._ownerLabel}.";
                return false;
            }
            baselineIdentity = file.Identity;
            failure = null;
            return true;
        }

        public ExclusiveAcquireResult AcquireExclusive()
        {
            if (session._file is not { } file)
            {
                return ExclusiveAcquireResult.Error($"The {session._ownerLabel} is closed.");
            }
            if (session._fileCoordinator is { } coord && coord.HasOtherRegisteredSession(session))
            {
                return ExclusiveAcquireResult.PeerBusy("Another in-process session holds the database open (DAO 3704).");
            }
            return file.TryAcquireExclusiveForSeal(out _swappedFromShared);
        }

        public bool TryVerifyExclusiveIdentityAndReadState(
            out FileIdentity exclusiveIdentity,
            out byte[] page0,
            out ulong extentPages,
            out bool hasLargeFileProperty,
            out string? failure)
        {
            page0 = new byte[session.Format.PageSize];
            extentPages = 0;
            hasLargeFileProperty = false;
            if (session._file is not { } file)
            {
                exclusiveIdentity = new FileIdentity(string.Empty, string.Empty, "none");
                failure = $"The {session._ownerLabel} is closed.";
                return false;
            }

            exclusiveIdentity = file.ActiveHandleIdentity;
            extentPages = file.GetExtent() / (ulong)session.Format.PageSize;
            TransferReceipt read0 = file.ReadAt(0, page0);
            if (read0.Status != TransferStatus.Complete || read0.ProvenPrefixBytes < (ulong)page0.Length)
            {
                failure = $"Failed to read Page 0 under exclusive seal admission (status={read0.Status}).";
                return false;
            }

            // Gate 4 Finding #4: probe authoritative MSysDb.LvProp("CalcDbLargeFile") through a dedicated 64 GiB
            // FilePageSource (never session._encryptedFile, whose ExtentPolicy may still be StandardMaxExtentBytes),
            // wrapping with a non-disposed EncryptedDatabaseFile only when an active page cipher transforms page 1+.
            var baseProbe = new FilePageSource(file, (uint)session.Format.PageSize, LargeFileMode.LargeFileMaxPageNumber, LargeFileMode.LargeFileMaxExtentBytes);
            IPageSource probeSource = session._encryptedFile is { ActiveCipher: { } cipher } && cipher.Transforms(1)
                ? new EncryptedDatabaseFile(file, baseProbe, session.Format.PageSize, cipher)
                : baseProbe;
            var probeCache = new PageCache(probeSource, file.Incarnation, session.Format.PageSize, 64);
            probeCache.NoteExtent(extentPages);
            hasLargeFileProperty = LargeFileProperty.TryRead(probeCache, session.Format, extentPages, out bool? enabled, out _)
                && enabled == true;

            _preSealDiskPage0 = page0;
            _verifiedExtentPages = extentPages;
            _verifiedHasLargeProp = hasLargeFileProperty;
            failure = null;
            return true;
        }

        public SealFlushResult WriteAndFlushSealedPage0(ReadOnlySpan<byte> sealedPage0)
        {
            if (session._file is not { } file)
            {
                return SealFlushResult.WriteFailed($"The {session._ownerLabel} is closed.");
            }
            byte[] copy = sealedPage0.ToArray();
            TransferReceipt written = file.WriteAt(0, copy);
            if (written.Status != TransferStatus.Complete || written.ProvenPrefixBytes < (ulong)copy.Length)
            {
                return written.ProvenPrefixBytes == 0
                    ? SealFlushResult.WriteFailed($"Page 0 seal write failed before bytes were submitted (status={written.Status}, Win32={written.NativeError}).")
                    : SealFlushResult.Uncertain($"Page 0 seal write partially completed ({written.ProvenPrefixBytes}/{copy.Length} bytes); on-disk state uncertain.");
            }
            FileOperationResult flushed = file.Flush();
            if (!flushed.Succeeded)
            {
                return SealFlushResult.Uncertain($"Page 0 seal FlushFileBuffers failed (Win32={flushed.NativeError}); on-disk durability uncertain.");
            }
            _sealedPage0 = copy;
            return SealFlushResult.Ok();
        }

        public bool TryReopenShared(out string? failure)
        {
            if (session._file is not { } file)
            {
                failure = $"The {session._ownerLabel} is closed.";
                return false;
            }
            if (!_swappedFromShared)
            {
                failure = null;
                return true;
            }
            _swappedFromShared = false;
            return file.TryFinishExclusiveSealAndReopenShared(out failure);
        }

        public bool TryRebaseFreshBase(out string? failure)
        {
            if (session._file is not { } file)
            {
                failure = $"The {session._ownerLabel} is closed.";
                return false;
            }
            byte[] page0 = _sealedPage0 ?? new byte[session.Format.PageSize];
            if (_sealedPage0 is null)
            {
                TransferReceipt read0 = file.ReadAt(0, page0);
                if (read0.Status != TransferStatus.Complete || read0.ProvenPrefixBytes < (ulong)page0.Length)
                {
                    failure = "Failed to reload sealed Page 0 during rebase.";
                    return false;
                }
            }
            session.ExtentPolicy.CurrentMaxExtentBytes = LargeFileMode.LargeFileMaxExtentBytes;
            bool extentGrew = _verifiedExtentPages > session._extentPages;
            session._extentPages = Math.Max(session._extentPages, _verifiedExtentPages);
            session.Cache.NoteExtent(session._extentPages);

            // Gate 4 Finding #2: refresh ALL clean cached frames (not only Page 0) and check the receipt before
            // advancing the Page 0 baseline so external peer writes to pages 1..N are never masked.
            ExternalInvalidationReceipt receipt = session.Cache.RefreshFromFile(pages: null);
            if (receipt.SessionClosed || receipt.SkippedActiveLoadPages.Count > 0)
            {
                failure = receipt.SessionClosed
                    ? "Page cache closed while rebasing fresh base after Page 0 seal."
                    : $"Page cache skipped {receipt.SkippedActiveLoadPages.Count} active-load page(s) while rebasing after Page 0 seal.";
                return false;
            }

            if (receipt.InvalidatedPages.Count > 0)
            {
                session.ExpressionPrograms.InvalidateSchema();
                session.PlanCache.InvalidateSchema();
            }

            bool nonSealPage0Changed = false;
            lock (session._externalRefreshGate)
            {
                if (session._lastObservedDiskPage0 is { Length: >= 21 } prevPage0
                    && _preSealDiskPage0 is { Length: >= 21 } preSealPage0)
                {
                    nonSealPage0Changed = !prevPage0.AsSpan(0, 20).SequenceEqual(preSealPage0.AsSpan(0, 20))
                        || ((prevPage0[20] & 0x7F) != (preSealPage0[20] & 0x7F))
                        || !prevPage0.AsSpan(21).SequenceEqual(preSealPage0.AsSpan(21));
                }
            }

            if (extentGrew || nonSealPage0Changed)
            {
                if (CatalogBootstrap.Open(session.Cache, session.Format, session.PageCount, out CatalogFailure? catFailure, readProperties: true) is not { } reloadedCatalog)
                {
                    failure = $"Failed to reload catalog while rebasing after Page 0 seal ({catFailure}).";
                    return false;
                }
                session.Catalog = reloadedCatalog;
                session.ExpressionPrograms.InvalidateSchema();
                session.PlanCache.InvalidateSchema();
                session._queries = null;
                session._queriesFailure = null;
                session._relationships = null;
                session._checkConstraints = null;
                session._relationshipContext = null;
            }

            if (ProfileSelector.Select(page0, out FileProfile? updatedProfile, session.Format) == ProfileRefusal.None
                && updatedProfile is not null)
            {
                session.Profile = updatedProfile;
            }
            if (DatabaseHeader.TryDecode(page0, session.Format, out DatabaseHeader? updatedHeader, out _) && updatedHeader is not null)
            {
                session.Header = updatedHeader;
            }
            session.LargeFileAdmission = LargeFileAdmissionPolicy.Evaluate(page0, session._extentPages, _verifiedHasLargeProp, session.Format);
            session.SyncExtentPolicyFromAdmission(session.LargeFileAdmission, session.Format);
            lock (session._externalRefreshGate)
            {
                session._lastObservedDiskPage0 = page0;
                if (file.LastLocalWriteUtc > session._lastObservedDiskWriteUtc)
                {
                    session._lastObservedDiskWriteUtc = file.LastLocalWriteUtc;
                }
            }
            failure = null;
            return true;
        }

        public void ReleaseExclusiveIfHeld()
        {
            if (_swappedFromShared && session._file is { } file)
            {
                _swappedFromShared = false;
                file.ReleaseExclusiveSealIfHeld();
            }
        }
    }

    /// <summary>
    /// Reload the committed catalog after a published catalog change, grow the tracked extent, notify the owner, and
    /// invalidate cached edit contexts so subsequent lookups recompile against the updated TableDef and relationships
    /// (deferring disposal of semantics still held by live open recordsets until session close).
    /// </summary>
    public string? SchemaPublished(ulong extentPages, Func<string, bool> isTableHeld, Action? onCatalogReloaded = null)
    {
        _extentPages = Math.Max(_extentPages, extentPages);
        ResetExternalPollThrottle();
        CatalogSnapshot previous = Catalog;
        if (CatalogBootstrap.Open(Cache, Format, PageCount, out CatalogFailure? failure, readProperties: true) is not { } catalog)
        {
            return "the catalog cannot be read after the catalog change: " + failure;
        }
        Catalog = catalog;
        ExpressionPrograms.InvalidateSchema();
        PlanCache.InvalidateSchema();
        RefreshLargeFileAdmission();
        _fileCoordinator?.RecordCatalogChange(this, previous, catalog, Format);
        _queries = null;
        _queriesFailure = null;
        _relationships = null;
        _checkConstraints = null;
        _relationshipContext = null;
        try
        {
            onCatalogReloaded?.Invoke();
        }
        finally
        {
            InvalidateEditContexts(isTableHeld);
        }
        return null;
    }

    /// <summary>
    /// A SQL DDL statement's catalog change was published: reloads the catalog and records any reload failure in
    /// <see cref="SchemaFailure"/> so subsequent schema writes and statements report it.
    /// </summary>
    public void SqlSchemaPublished(ulong extentPages, Func<string, bool> isTableHeld, Action? onCatalogReloaded = null) =>
        _schemaFailure = SchemaPublished(extentPages, isTableHeld, onCatalogReloaded);

    /// <summary>
    /// End any lazy write burst and, if this session's publications cleared a page-1 global-map bit or scheduled
    /// ReleasedAtClose pages, publish the closing commit that sets those global-map free bits and advances the page-0
    /// counter (R-CRASH-1, R-FMT-2; jh6s, nv5x, zfrp).
    /// </summary>
    public (MutationOpen Open, string? Detail) CloseCommit(TransactionCoordinator transactions)
    {
        transactions.EndLazyBurst(Cache);
        if (transactions.NeedsCloseCommit(Cache))
        {
            return transactions.PublishCloseCommit(Cache);
        }
        return (MutationOpen.None, null);
    }

    public void DisposeFile()
    {
        SessionFile? file = _file;
        _file = null;
        InProcessFileCoordinator? coordinator = _fileCoordinator;
        _fileCoordinator = null;
        Cache.OnWriteLockAcquired = null;

        Exception? firstFailure = null;
        if (file is not null)
        {
            file.OnPagesWritten = null;
            file.OnLocalPage0Written = null;
            try
            {
                file.Dispose();
            }
            catch (Exception ex)
            {
                firstFailure = ex;
            }
        }
        if (coordinator is not null)
        {
            try
            {
                FileSessionPool.UnregisterSession(coordinator, this);
            }
            catch (Exception ex)
            {
                firstFailure = firstFailure is null ? ex : new AggregateException(firstFailure, ex);
            }
        }
        if (firstFailure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }
    }

    public void DisposeLockFile()
    {
        INativeRangeAdapter? nativeLocks;
        ICompanionLockFile? writerLock;
        ICompanionLockFile? lockFile;
        string fullPath;
        List<NativeGrant>? grantsToRelease = null;
        lock (_nativeLockGate)
        {
            nativeLocks = _nativeLocks;
            _nativeLocks = null;
            fullPath = _fullPath;
            if (nativeLocks is not null)
            {
                if (_databaseLockModeGrant is { } modeGrant)
                {
                    (grantsToRelease ??= []).Add(modeGrant);
                }
                foreach (var entry in _rowEditLocks.Values)
                {
                    (grantsToRelease ??= []).Add(entry.Grant);
                }
                foreach (var entry in _pageEditLocks.Values)
                {
                    (grantsToRelease ??= []).Add(entry.Grant);
                }
                foreach (var entry in _tableExclusiveLocks.Values)
                {
                    (grantsToRelease ??= []).Add(entry.Grant);
                }
                foreach (var entry in _tableDenyWriteLocks.Values)
                {
                    (grantsToRelease ??= []).Add(entry.Grant);
                }
                foreach (var entry in _tableOpenLocks.Values)
                {
                    if (entry.IntentGrant is not null)
                    {
                        (grantsToRelease ??= []).Add(entry.IntentGrant);
                    }
                    if (entry.ReadGrant is not null)
                    {
                        (grantsToRelease ??= []).Add(entry.ReadGrant);
                    }
                }
            }
            if (fullPath.Length > 0)
            {
                foreach (KeyValuePair<ulong, (int ReadRefCount, int IntentRefCount, NativeGrant? ReadGrant, NativeGrant? IntentGrant)> entry in _tableOpenLocks)
                {
                    SameThreadOsLockTracker.Unregister(this, fullPath, OsLockKind.TableOpen, entry.Key);
                    if (entry.Value.IntentGrant is not null)
                    {
                        SameThreadOsLockTracker.Unregister(this, fullPath, OsLockKind.TableOpenIntent, entry.Key);
                    }
                }
                foreach (ulong tablePage in _tableDenyWriteLocks.Keys)
                {
                    SameThreadOsLockTracker.Unregister(this, fullPath, OsLockKind.TableDenyWrite, tablePage);
                }
                foreach (ulong tablePage in _tableExclusiveLocks.Keys)
                {
                    SameThreadOsLockTracker.Unregister(this, fullPath, OsLockKind.TableExclusive, tablePage);
                }
                foreach (ulong page in _pageEditLocks.Keys)
                {
                    SameThreadOsLockTracker.Unregister(this, fullPath, OsLockKind.PageExclusive, page);
                }
                foreach (ulong page in _rowLocksPerPage.Keys)
                {
                    SameThreadOsLockTracker.Unregister(this, fullPath, OsLockKind.PageShared, page);
                }
                foreach ((ulong page, int row) in _rowEditLocks.Keys)
                {
                    SameThreadOsLockTracker.Unregister(this, fullPath, OsLockKind.RowExclusive, RowTrackerKey(page, row));
                }
            }
            _tableOpenLocks.Clear();
            _tableDenyWriteLocks.Clear();
            _tableExclusiveLocks.Clear();
            _pageEditLocks.Clear();
            _rowLocksPerPage.Clear();
            _rowEditLocks.Clear();
            _externalConflictPages.Clear();
            _databaseLockModeGrant = null;
            _databaseLockModeConfigured = false;
            _databaseRowLockModeActive = false;
            writerLock = _writerLockFile;
            _writerLockFile = null;
            lockFile = _lockFile;
            _lockFile = null;
        }

        Exception? firstFailure = null;
        if (nativeLocks is not null && grantsToRelease is not null)
        {
            // Release every tracked grant explicitly before disposal so non-IDisposable INativeRangeAdapter
            // implementations (e.g. PortableNativeRangeAdapter) never leak active grants (Gate 4 Finding #3).
            foreach (NativeGrant grant in grantsToRelease)
            {
                try
                {
                    nativeLocks.Release(grant);
                }
                catch (Exception ex)
                {
                    firstFailure = firstFailure is null ? ex : new AggregateException(firstFailure, ex);
                }
            }
        }
        if (nativeLocks is IDisposable disposableNativeLocks)
        {
            try
            {
                disposableNativeLocks.Dispose();
            }
            catch (Exception ex)
            {
                firstFailure = firstFailure is null ? ex : new AggregateException(firstFailure, ex);
            }
        }
        if (writerLock is not null)
        {
            try
            {
                writerLock.Dispose();
            }
            catch (Exception ex)
            {
                firstFailure = firstFailure is null ? ex : new AggregateException(firstFailure, ex);
            }
        }
        if (lockFile is not null)
        {
            try
            {
                lockFile.Dispose();
            }
            catch (Exception ex)
            {
                firstFailure = firstFailure is null ? ex : new AggregateException(firstFailure, ex);
            }
        }
        if (firstFailure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }
    }

    public void DisposeEditContexts()
    {
        Dictionary<int, TableEditContext>? contexts = _editContexts;
        _editContexts = null;
        List<MutationSemantics>? retired = _retiredSemantics;
        _retiredSemantics = null;

        List<Exception>? failures = null;
        if (contexts is not null)
        {
            foreach (TableEditContext context in contexts.Values)
            {
                try
                {
                    context.Semantics.Dispose();
                }
                catch (Exception ex)
                {
                    (failures ??= []).Add(ex);
                }
            }
        }
        if (retired is not null)
        {
            foreach (MutationSemantics semantics in retired)
            {
                try
                {
                    semantics.Dispose();
                }
                catch (Exception ex)
                {
                    (failures ??= []).Add(ex);
                }
            }
        }
        if (failures is { Count: 1 })
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }
        if (failures is { Count: > 1 })
        {
            throw new AggregateException(failures);
        }
    }

    public void DisposeAll()
    {
        ExpressionPrograms.Clear();
        PlanCache.Clear();
        List<Exception>? failures = null;
        foreach (Action step in new Action[] { DisposeEditContexts, DisposeLockFile, DisposeFile })
        {
            try
            {
                step();
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(ex);
            }
        }
        if (failures is { Count: 1 })
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }
        if (failures is { Count: > 1 })
        {
            throw new AggregateException(failures);
        }
    }

    private void InvalidateEditContexts(Func<string, bool> isTableHeld)
    {
        if (_editContexts is not { } contexts)
        {
            return;
        }
        foreach ((int id, TableEditContext context) in contexts.ToArray())
        {
            if (isTableHeld(context.Semantics.TableName))
            {
                (_retiredSemantics ??= []).Add(context.Semantics);
            }
            else
            {
                context.Semantics.Dispose();
            }
            contexts.Remove(id);
        }
    }

    private static ReadOnlyMemory<byte> Copy(PagePin pin)
    {
        using (pin)
        {
            return pin.Bytes.ToArray();
        }
    }

    private static HashSet<ulong> CollectTableMetadataPages(TableDefinition table)
    {
        var tablePages = new HashSet<ulong> { table.FirstPage, table.OwnedMap.Page, table.FreeMap.Page };
        foreach (StreamSegment seg in table.Segments)
        {
            if (seg.Page != 0)
            {
                tablePages.Add(seg.Page);
            }
        }
        foreach (PhysicalIndex ix in table.PhysicalIndexes)
        {
            if (ix.RootPage != 0)
            {
                tablePages.Add(ix.RootPage);
            }
            if (ix.OwnedMap.Page != 0)
            {
                tablePages.Add(ix.OwnedMap.Page);
            }
        }
        foreach (LvalColumnMapSpec lm in table.LongValueMaps)
        {
            if (lm.OwnedMap.Page != 0)
            {
                tablePages.Add(lm.OwnedMap.Page);
            }
            if (lm.FreeMap.Page != 0)
            {
                tablePages.Add(lm.FreeMap.Page);
            }
        }
        return tablePages;
    }

    private void CollectUsageMapBitmapPages(PageSource source, RowLocator map, HashSet<ulong> bitmapPages)
    {
        if (map.Page == 0)
        {
            return;
        }
        using PagePin? pin = source.Pin(map.Page).Pin;
        if (pin is null || DataPages.CheckedSlot(pin.Bytes, map.Row, Format, out _) is not { } slot)
        {
            return;
        }
        if (MapDeclaration.Decode(pin.Bytes.Slice(slot.Start, slot.Length), Format, out _) is { IsInline: false } decl)
        {
            foreach (uint bp in decl.BitmapPages)
            {
                if (bp != 0 && bp < PageCount)
                {
                    bitmapPages.Add(bp);
                }
            }
        }
    }

    private void AddUsageMapPages(PageSource source, RowLocator map, HashSet<ulong> pages)
    {
        if (map.Page == 0)
        {
            return;
        }
        if (UsageMaps.Pages(source, Format, map, PageCount, out _) is { } mapPages)
        {
            foreach (uint p in mapPages)
            {
                pages.Add(p);
            }
        }
    }

    private void RetireEditContext(int tableId)
    {
        ExpressionPrograms.InvalidateSchema();
        PlanCache.InvalidateSchema();
        if (_editContexts is not null && _editContexts.Remove(tableId, out TableEditContext? existing))
        {
            (_retiredSemantics ??= []).Add(existing.Semantics);
        }
    }

    private void RetireEditContextsForPages(IReadOnlyList<ulong> invalidatedPages)
    {
        if (invalidatedPages.Count == 0)
        {
            return;
        }
        ExpressionPrograms.InvalidateSchema();
        PlanCache.InvalidateSchema();
        if (_editContexts is null || _editContexts.Count == 0)
        {
            return;
        }
        HashSet<ulong> invalidatedSet = invalidatedPages.Count == 1
            ? [invalidatedPages[0]]
            : new HashSet<ulong>(invalidatedPages);
        List<int>? toRetire = null;
        foreach ((int tableId, TableEditContext context) in _editContexts)
        {
            bool match = invalidatedSet.Contains((ulong)(uint)tableId);
            if (!match)
            {
                foreach (StreamSegment seg in context.Semantics.Table.Segments)
                {
                    if (invalidatedSet.Contains(seg.Page))
                    {
                        match = true;
                        break;
                    }
                }
            }
            if (match)
            {
                (toRetire ??= []).Add(tableId);
            }
        }
        if (toRetire is not null)
        {
            foreach (int tableId in toRetire)
            {
                RetireEditContext(tableId);
            }
        }
    }

    private void RetireAllEditContexts()
    {
        ExpressionPrograms.InvalidateSchema();
        PlanCache.InvalidateSchema();
        if (_editContexts is not { Count: > 0 } contexts)
        {
            return;
        }
        foreach (TableEditContext existing in contexts.Values)
        {
            (_retiredSemantics ??= []).Add(existing.Semantics);
        }
        contexts.Clear();
    }

    private void RequeueSkippedPages(IReadOnlyList<ulong> skippedPages, HashSet<ulong>? clearedConflictPages, ulong extentPages)
    {
        if (skippedPages.Count == 0 || _fileCoordinator is null)
        {
            return;
        }
        _fileCoordinator.RequeueExternallyModifiedPages(this, skippedPages);
        if (clearedConflictPages is { Count: > 0 })
        {
            List<ulong>? skippedConflict = null;
            foreach (ulong page in skippedPages)
            {
                if (clearedConflictPages.Contains(page))
                {
                    (skippedConflict ??= []).Add(page);
                }
            }
            if (skippedConflict is not null)
            {
                _fileCoordinator.RequeueConflictInvalidatedPages(this, skippedConflict, extentPages);
            }
        }
    }

    private bool RefreshTableDefChain(uint firstPage)
    {
        const int MaxTableDefSegments = 64;
        var visited = new HashSet<uint>();
        bool refreshedAny = false;
        uint current = firstPage;
        while (current != 0 && visited.Add(current) && visited.Count <= MaxTableDefSegments)
        {
            if (RefreshExternallyModifiedPages(filterPages: [current]))
            {
                refreshedAny = true;
            }
            using PagePin? pin = Cache.Pin(current).Pin;
            if (pin is null || pin.Bytes.Length != Format.PageSize || pin.Bytes[Format.DataPage.Kind.Offset] != 0x02)
            {
                break;
            }
            uint next = (uint)Format.TableDef.NextPage.Read(pin.Bytes);
            if (next == 0 || next >= PageCount)
            {
                break;
            }
            current = next;
        }
        return refreshedAny;
    }

    private enum OsLockKind : byte
    {
        TableOpen,
        TableOpenIntent,
        TableDenyWrite,
        TableExclusive,
        PageExclusive,
        PageShared,
        RowExclusive,
    }

    /// <summary>
    /// Tracks active OS <c>.laccdb</c>/<c>.ldb</c> table, page, and row locks held by sessions in this process by
    /// managed thread so a single-threaded caller with two unpooled sessions does not sleep through
    /// <see cref="LockWaitPolicy"/> waiting on itself while multi-thread and multi-process contenders wait normally.
    /// </summary>
    private static class SameThreadOsLockTracker
    {
        private readonly record struct HolderEntry(ComDatabaseSession Session, int ThreadId);
        private static readonly Lock Gate = new();
        private static readonly Dictionary<(string FullPath, OsLockKind Kind, ulong Key), List<HolderEntry>> Active = new(KeyComparer.Instance);

        public static void Register(ComDatabaseSession session, string fullPath, OsLockKind kind, ulong key)
        {
            var dictKey = (fullPath, kind, key);
            var entry = new HolderEntry(session, Environment.CurrentManagedThreadId);
            lock (Gate)
            {
                if (!Active.TryGetValue(dictKey, out List<HolderEntry>? list))
                {
                    Active[dictKey] = list = [];
                }
                list.Add(entry);
            }
        }

        public static void Unregister(ComDatabaseSession session, string fullPath, OsLockKind kind, ulong key)
        {
            var dictKey = (fullPath, kind, key);
            lock (Gate)
            {
                if (!Active.TryGetValue(dictKey, out List<HolderEntry>? list))
                {
                    return;
                }
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (ReferenceEquals(list[i].Session, session))
                    {
                        list.RemoveAt(i);
                        break;
                    }
                }
                if (list.Count == 0)
                {
                    Active.Remove(dictKey);
                }
            }
        }

        public static bool IsHeldByOtherOnCurrentThread(ComDatabaseSession requester, string fullPath, OsLockKind kind, ulong key)
        {
            int threadId = Environment.CurrentManagedThreadId;
            lock (Gate)
            {
                if (!Active.TryGetValue((fullPath, kind, key), out List<HolderEntry>? list))
                {
                    return false;
                }
                for (int i = 0; i < list.Count; i++)
                {
                    if (!ReferenceEquals(list[i].Session, requester) && list[i].ThreadId == threadId)
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        public static bool IsHeldByOtherInProcess(ComDatabaseSession requester, string fullPath, OsLockKind kind, ulong key, EngineKind? requiredHolderKind = null)
        {
            lock (Gate)
            {
                if (!Active.TryGetValue((fullPath, kind, key), out List<HolderEntry>? list))
                {
                    return false;
                }
                for (int i = 0; i < list.Count; i++)
                {
                    ComDatabaseSession holder = list[i].Session;
                    if (!ReferenceEquals(holder, requester)
                        && (requiredHolderKind is null || holder._attachedEngineKind == requiredHolderKind))
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        public static int ActiveCount(string fullPath)
        {
            int total = 0;
            lock (Gate)
            {
                foreach (KeyValuePair<(string FullPath, OsLockKind Kind, ulong Key), List<HolderEntry>> kv in Active)
                {
                    if (StringComparer.OrdinalIgnoreCase.Equals(kv.Key.FullPath, fullPath))
                    {
                        total += kv.Value.Count;
                    }
                }
            }
            return total;
        }

        private sealed class KeyComparer : IEqualityComparer<(string FullPath, OsLockKind Kind, ulong Key)>
        {
            public static readonly KeyComparer Instance = new();

            public bool Equals((string FullPath, OsLockKind Kind, ulong Key) x, (string FullPath, OsLockKind Kind, ulong Key) y) =>
                x.Kind == y.Kind
                && x.Key == y.Key
                && StringComparer.OrdinalIgnoreCase.Equals(x.FullPath, y.FullPath);

            public int GetHashCode((string FullPath, OsLockKind Kind, ulong Key) obj) =>
                HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.FullPath), obj.Kind, obj.Key);
        }
    }

    public bool TryAcquireExternalTableOpenLock(ulong tableDefPage, out string holderUser, out string holderMachine) =>
        TryAcquireExternalTableOpenLock(tableDefPage, default, out holderUser, out holderMachine);

    internal static int ActiveSameThreadLockCountForTest(string fullPath) =>
        SameThreadOsLockTracker.ActiveCount(fullPath);

    internal byte[]? ReadDiskPage0Snapshot()
    {
        if (_file is not { } file)
        {
            return null;
        }
        byte[] buf = new byte[Format.PageSize];
        TransferReceipt receipt = file.ReadAt(0, buf);
        return receipt.Status == TransferStatus.Complete && receipt.ProvenPrefixBytes >= (ulong)Format.PageSize
            ? buf
            : null;
    }

    private ulong[] TakeExternalConflictPages()
    {
        lock (_nativeLockGate)
        {
            if (_externalConflictPages.Count == 0)
            {
                return [];
            }
            ulong[] pages = [.. _externalConflictPages];
            _externalConflictPages.Clear();
            return pages;
        }
    }

    private static bool TryReadDiskPage0(SessionFile file, Memory<byte> destination)
    {
        TransferReceipt receipt = file.ReadAt(0, destination);
        return receipt.Status == TransferStatus.Complete && receipt.ProvenPrefixBytes >= (ulong)destination.Length;
    }

    private bool TrySnapshotPendingExternalRefreshEpoch(out long refreshEpoch)
    {
        lock (_externalRefreshGate)
        {
            refreshEpoch = _externalOsWriteEpoch;
            return refreshEpoch > _fullyRefreshedExternalOsEpoch;
        }
    }

    private void CompleteFullExternalOsRefresh(long refreshEpoch)
    {
        lock (_externalRefreshGate)
        {
            if (refreshEpoch > _fullyRefreshedExternalOsEpoch)
            {
                _fullyRefreshedExternalOsEpoch = refreshEpoch;
            }
            if (_externalOsWriteEpoch == refreshEpoch)
            {
                _refreshedExternalOsPages.Clear();
                _firstPendingExternalOsTickMs = 0;
                _firstPendingExternalOsWriteUtc = default;
            }
        }
        ResetExternalPollThrottle();
    }

    private IReadOnlyCollection<ulong> CollectUnrefreshedTargets(
        IReadOnlyCollection<ulong> filterPages,
        ulong[] coordinatorModified,
        long refreshEpoch)
    {
        var targets = new HashSet<ulong>(filterPages.Count + coordinatorModified.Length);
        foreach (ulong p in coordinatorModified)
        {
            targets.Add(p);
        }
        lock (_externalRefreshGate)
        {
            bool epochCurrent = _externalOsWriteEpoch == refreshEpoch;
            foreach (ulong p in filterPages)
            {
                if (!epochCurrent || !_refreshedExternalOsPages.Contains(p))
                {
                    targets.Add(p);
                }
            }
        }
        return targets;
    }

    private void MarkTargetedExternalPagesRefreshed(
        IReadOnlyCollection<ulong> targets,
        IReadOnlyList<ulong> skippedPages,
        long refreshEpoch)
    {
        HashSet<ulong>? skippedSet = skippedPages.Count == 0 ? null : new HashSet<ulong>(skippedPages);
        lock (_externalRefreshGate)
        {
            if (_externalOsWriteEpoch != refreshEpoch)
            {
                return;
            }
            foreach (ulong p in targets)
            {
                if (skippedSet is null || !skippedSet.Contains(p))
                {
                    _refreshedExternalOsPages.Add(p);
                }
            }
        }
    }

    private void RequeueSkippedExternalConflictPages(ulong[] externalConflictPages, IReadOnlyList<ulong> skippedPages)
    {
        lock (_nativeLockGate)
        {
            foreach (ulong skipped in skippedPages)
            {
                if (ContainsPage(externalConflictPages, skipped))
                {
                    _externalConflictPages.Add(skipped);
                }
            }
        }
    }

    public bool TryAcquireExternalTableOpenLock(
        ulong tableDefPage,
        LockWaitPolicy waitPolicy,
        out string holderUser,
        out string holderMachine) =>
        TryAcquireExternalTableOpenLock(
            tableDefPage,
            waitPolicy,
            readOnly: false,
            isTableType: true,
            out _,
            out _,
            out holderUser,
            out holderMachine);

    /// <summary>
    /// Acquire ref-counted per-slot OS table-open locks on <paramref name="tableDefPage"/> honoring <c>dbReadOnly</c>,
    /// <c>dbDenyWrite</c>, and <c>dbDenyRead</c> semantics
    /// (<c>evidence/r-q100-ready-gate/lock-xproc-pessimistic-page-vs-row-and-timeout-accdb-mdb</c> <c>9e1e971ea2.a1</c>
    /// calls b:66..86, b:203..223; <c>evidence/r-lock-3-4-txn/write-deny-options</c> <c>01b104a62c.a1</c>).
    /// When a peer holds <c>dbDenyWrite</c>:
    /// - Table-type (<paramref name="isTableType"/> = true) fails with <see cref="ExternalTableLockConflict.InUse"/> (<c>3262</c>);
    /// - <paramref name="readOnly"/> dynaset succeeds without acquiring write-intent;
    /// - Writable dynaset (<paramref name="isTableType"/> = false, <paramref name="readOnly"/> = false) succeeds with
    ///   <paramref name="downgradedReadOnly"/> = true so subsequent <c>Edit</c> fails <c>3027</c>.
    /// </summary>
    public bool TryAcquireExternalTableOpenLock(
        ulong tableDefPage,
        LockWaitPolicy waitPolicy,
        bool readOnly,
        bool isTableType,
        out bool downgradedReadOnly,
        out ExternalTableLockConflict conflict,
        out string holderUser,
        out string holderMachine)
    {
        downgradedReadOnly = false;
        conflict = ExternalTableLockConflict.None;
        holderUser = "admin";
        holderMachine = LocalMachineName;
        if (Exclusive || tableDefPage == 0)
        {
            return true;
        }
        ICompanionLockFile? lf;
        INativeRangeAdapter? adapter;
        string fullPath;
        bool alreadyHoldsExclusive;
        bool alreadyHoldsDenyWrite;
        bool wantIntent = isTableType || !readOnly;
        bool needReadGrant;
        bool needIntentGrant;
        bool reservedReadRef = false;
        lock (_nativeLockGate)
        {
            if (_lockFile is null || _nativeLocks is null)
            {
                if (ReadOnly)
                {
                    return true;
                }
                conflict = ExternalTableLockConflict.InUse;
                return false;
            }
            alreadyHoldsExclusive = _tableExclusiveLocks.ContainsKey(tableDefPage);
            alreadyHoldsDenyWrite = _tableDenyWriteLocks.ContainsKey(tableDefPage);
            if (_tableOpenLocks.TryGetValue(tableDefPage, out var existing))
            {
                bool hasRead = existing.ReadGrant is not null || alreadyHoldsExclusive;
                bool hasIntent = !wantIntent || existing.IntentGrant is not null || alreadyHoldsDenyWrite;
                if (hasRead && hasIntent)
                {
                    _tableOpenLocks[tableDefPage] = (
                        existing.ReadRefCount + 1,
                        wantIntent ? existing.IntentRefCount + 1 : existing.IntentRefCount,
                        existing.ReadGrant,
                        existing.IntentGrant);
                    return true;
                }
                needReadGrant = !hasRead;
                needIntentGrant = wantIntent && !hasIntent;
                if (!needReadGrant && existing.ReadGrant is not null)
                {
                    // Reserve ReadRefCount before releasing _nativeLockGate so a concurrent release cannot drop
                    // ReadGrant while we wait on intentOffset (Gate 4 Finding #3).
                    _tableOpenLocks[tableDefPage] = (existing.ReadRefCount + 1, existing.IntentRefCount, existing.ReadGrant, existing.IntentGrant);
                    reservedReadRef = true;
                }
            }
            else
            {
                needReadGrant = !alreadyHoldsExclusive;
                needIntentGrant = wantIntent && !alreadyHoldsDenyWrite;
            }
            lf = _lockFile;
            adapter = _nativeLocks;
            fullPath = _fullPath;
        }

        ulong readOffset = CompanionLockOffsets.TableReadLockOffset(tableDefPage, lf.Slot);
        ulong intentOffset = CompanionLockOffsets.TableWriteIntentLockOffset(tableDefPage, lf.Slot);
        int retries = Math.Max(0, waitPolicy.Retries);
        int delayMs = Math.Max(0, (int)waitPolicy.Delay.TotalMilliseconds);

        NativeGrant? readGrant = null;
        if (needReadGrant)
        {
            for (int attempt = 0; ; attempt++)
            {
                NativeRangeAcquireResult readRes = adapter.Acquire(CreateLockFileRequest(readOffset, 1UL, NativeLockMode.Exclusive));
                if (readRes.Granted && readRes.Grant is not null)
                {
                    readGrant = readRes.Grant;
                    break;
                }
                if (attempt >= retries
                    || (fullPath.Length > 0 && SameThreadOsLockTracker.IsHeldByOtherOnCurrentThread(this, fullPath, OsLockKind.TableExclusive, tableDefPage)))
                {
                    conflict = ExternalTableLockConflict.Exclusive;
                    if (lf.TryFindTableLockHolder(tableDefPage, out string? u, out string? m) && u is not null && m is not null)
                    {
                        holderUser = u;
                        holderMachine = m;
                    }
                    else
                    {
                        TryReadExternalLockHolder(out holderUser, out holderMachine);
                    }
                    return false;
                }
                if (delayMs > 0)
                {
                    Thread.Sleep(delayMs);
                }
            }
        }

        NativeGrant? intentGrant = null;
        bool acquiredIntent = wantIntent;
        if (needIntentGrant)
        {
            ulong denyBandStart = CompanionLockOffsets.TableDenyWriteExclusiveRangeOffset(tableDefPage);
            int ownIndex = lf.Slot - 1;
            int intentRetries = isTableType ? retries : 0;
            int intentDelayMs = isTableType ? delayMs : 0;
            for (int attempt = 0; ; attempt++)
            {
                NativeRangeAcquireResult intentRes = adapter.Acquire(CreateLockFileRequest(intentOffset, 1UL, NativeLockMode.Exclusive));
                if (intentRes.Granted && intentRes.Grant is not null)
                {
                    // II-09 §20 Dekker check: after locking our own 0x5000+s byte, verify no other slot holds
                    // a 0x6000+(tdef<<9)+other dbDenyWrite lock (ACE 16 or CalcDb peer).
                    if (TryProbeBandExcludingSlot(adapter, denyBandStart, CompanionLockOffsets.MaxSlots, ownIndex))
                    {
                        intentGrant = intentRes.Grant;
                        break;
                    }
                    adapter.Release(intentRes.Grant);
                }
                if (attempt >= intentRetries
                    || (fullPath.Length > 0 && SameThreadOsLockTracker.IsHeldByOtherOnCurrentThread(this, fullPath, OsLockKind.TableDenyWrite, tableDefPage)))
                {
                    if (!isTableType)
                    {
                        // Peer holds dbDenyWrite: rw dynaset still opens, downgraded to read-only (Edit fails 3027;
                        // evidence/r-q100-ready-gate/lock-xproc-pessimistic-page-vs-row-and-timeout-accdb-mdb b:75-76, b:212-213).
                        downgradedReadOnly = true;
                        acquiredIntent = false;
                        break;
                    }
                    if (readGrant is not null)
                    {
                        adapter.Release(readGrant);
                    }
                    if (reservedReadRef)
                    {
                        ReleaseExternalTableOpenLock(tableDefPage, releaseRead: true, releaseIntent: false);
                    }
                    conflict = ExternalTableLockConflict.InUse;
                    if (lf.TryFindTableLockHolder(tableDefPage, out string? u, out string? m) && u is not null && m is not null)
                    {
                        holderUser = u;
                        holderMachine = m;
                    }
                    else
                    {
                        TryReadExternalLockHolder(out holderUser, out holderMachine);
                    }
                    return false;
                }
                if (intentDelayMs > 0)
                {
                    Thread.Sleep(intentDelayMs);
                }
            }
        }

        lock (_nativeLockGate)
        {
            if (_lockFile is null || _nativeLocks is null)
            {
                if (intentGrant is not null)
                {
                    adapter.Release(intentGrant);
                }
                if (readGrant is not null)
                {
                    adapter.Release(readGrant);
                }
                if (ReadOnly)
                {
                    return true;
                }
                conflict = ExternalTableLockConflict.InUse;
                return false;
            }
            if (_tableOpenLocks.TryGetValue(tableDefPage, out var raced))
            {
                NativeGrant? finalRead = raced.ReadGrant ?? readGrant;
                if (raced.ReadGrant is not null && readGrant is not null)
                {
                    adapter.Release(readGrant);
                }
                else if (finalRead is null && !_tableExclusiveLocks.ContainsKey(tableDefPage))
                {
                    NativeRangeAcquireResult fallbackRead = adapter.Acquire(CreateLockFileRequest(readOffset, 1UL, NativeLockMode.Exclusive));
                    if (fallbackRead.Granted && fallbackRead.Grant is not null)
                    {
                        finalRead = fallbackRead.Grant;
                    }
                }
                bool hadIntentGrant = raced.IntentGrant is not null;
                NativeGrant? finalIntent = raced.IntentGrant ?? intentGrant;
                if (raced.IntentGrant is not null && intentGrant is not null)
                {
                    adapter.Release(intentGrant);
                }
                else if (acquiredIntent && finalIntent is null && !_tableDenyWriteLocks.ContainsKey(tableDefPage))
                {
                    NativeRangeAcquireResult fallbackIntent = adapter.Acquire(CreateLockFileRequest(intentOffset, 1UL, NativeLockMode.Exclusive));
                    if (fallbackIntent.Granted && fallbackIntent.Grant is not null)
                    {
                        finalIntent = fallbackIntent.Grant;
                    }
                }
                if (!hadIntentGrant && finalIntent is not null && fullPath.Length > 0)
                {
                    SameThreadOsLockTracker.Register(this, fullPath, OsLockKind.TableOpenIntent, tableDefPage);
                }
                _tableOpenLocks[tableDefPage] = (
                    reservedReadRef ? raced.ReadRefCount : raced.ReadRefCount + 1,
                    acquiredIntent ? raced.IntentRefCount + 1 : raced.IntentRefCount,
                    finalRead,
                    finalIntent);
            }
            else
            {
                if (readGrant is null && !_tableExclusiveLocks.ContainsKey(tableDefPage))
                {
                    NativeRangeAcquireResult fallbackRead = adapter.Acquire(CreateLockFileRequest(readOffset, 1UL, NativeLockMode.Exclusive));
                    if (fallbackRead.Granted && fallbackRead.Grant is not null)
                    {
                        readGrant = fallbackRead.Grant;
                    }
                }
                if (acquiredIntent && intentGrant is null && !_tableDenyWriteLocks.ContainsKey(tableDefPage))
                {
                    NativeRangeAcquireResult fallbackIntent = adapter.Acquire(CreateLockFileRequest(intentOffset, 1UL, NativeLockMode.Exclusive));
                    if (fallbackIntent.Granted && fallbackIntent.Grant is not null)
                    {
                        intentGrant = fallbackIntent.Grant;
                    }
                }
                _tableOpenLocks[tableDefPage] = (1, acquiredIntent ? 1 : 0, readGrant, intentGrant);
                if (fullPath.Length > 0)
                {
                    SameThreadOsLockTracker.Register(this, fullPath, OsLockKind.TableOpen, tableDefPage);
                    if (intentGrant is not null)
                    {
                        SameThreadOsLockTracker.Register(this, fullPath, OsLockKind.TableOpenIntent, tableDefPage);
                    }
                }
            }
        }
        return true;
    }

    /// <summary>
    /// Transiently probe the per-slot table-read and table-write-intent locks on <paramref name="tableDefPage"/>
    /// before executing DML (<c>UPDATE</c>/<c>DELETE</c>/<c>INSERT</c>), failing <see cref="ExternalTableLockConflict.Exclusive"/>
    /// (<c>3261</c>) under peer <c>dbDenyRead</c> / DDL exclusive lock and <see cref="ExternalTableLockConflict.InUse"/>
    /// (<c>3262</c>) under peer <c>dbDenyWrite</c>
    /// (<c>evidence/r-q100-ready-gate/lock-xproc-pessimistic-page-vs-row-and-timeout-accdb-mdb</c> <c>9e1e971ea2.a1</c>
    /// calls b:79, b:86, b:216, b:223; <c>evidence/r-lock-3-4-txn/write-deny-options</c> <c>01b104a62c.a1</c> calls b:10, b:46).
    /// </summary>
    public bool TryProbeExternalTableForWrite(
        ulong tableDefPage,
        LockWaitPolicy waitPolicy,
        out ExternalTableLockConflict conflict,
        out string holderUser,
        out string holderMachine)
    {
        conflict = ExternalTableLockConflict.None;
        holderUser = "admin";
        holderMachine = LocalMachineName;
        if (Exclusive || tableDefPage == 0)
        {
            return true;
        }
        ICompanionLockFile? lf;
        INativeRangeAdapter? adapter;
        string fullPath;
        bool checkRead;
        bool checkIntent;
        lock (_nativeLockGate)
        {
            if (_lockFile is null || _nativeLocks is null)
            {
                if (ReadOnly)
                {
                    return true;
                }
                conflict = ExternalTableLockConflict.InUse;
                return false;
            }
            bool hasOwnOpen = _tableOpenLocks.TryGetValue(tableDefPage, out var open);
            checkRead = !_tableExclusiveLocks.ContainsKey(tableDefPage) && !(hasOwnOpen && open.ReadGrant is not null);
            checkIntent = !_tableDenyWriteLocks.ContainsKey(tableDefPage) && !(hasOwnOpen && open.IntentGrant is not null);
            if (!checkRead && !checkIntent)
            {
                return true;
            }
            lf = _lockFile;
            adapter = _nativeLocks;
            fullPath = _fullPath;
        }

        int retries = Math.Max(0, waitPolicy.Retries);
        int delayMs = Math.Max(0, (int)waitPolicy.Delay.TotalMilliseconds);

        if (checkRead)
        {
            ulong readOffset = CompanionLockOffsets.TableReadLockOffset(tableDefPage, lf.Slot);
            for (int attempt = 0; ; attempt++)
            {
                NativeRangeAcquireResult res = adapter.Acquire(CreateLockFileRequest(readOffset, 1UL, NativeLockMode.Exclusive));
                if (res.Granted && res.Grant is not null)
                {
                    adapter.Release(res.Grant);
                    break;
                }
                if (attempt >= retries
                    || (fullPath.Length > 0 && SameThreadOsLockTracker.IsHeldByOtherOnCurrentThread(this, fullPath, OsLockKind.TableExclusive, tableDefPage)))
                {
                    conflict = ExternalTableLockConflict.Exclusive;
                    if (lf.TryFindTableLockHolder(tableDefPage, out string? u, out string? m) && u is not null && m is not null)
                    {
                        holderUser = u;
                        holderMachine = m;
                    }
                    else
                    {
                        TryReadExternalLockHolder(out holderUser, out holderMachine);
                    }
                    return false;
                }
                if (delayMs > 0)
                {
                    Thread.Sleep(delayMs);
                }
            }
        }

        if (checkIntent)
        {
            ulong intentOffset = CompanionLockOffsets.TableWriteIntentLockOffset(tableDefPage, lf.Slot);
            ulong denyBandStart = CompanionLockOffsets.TableDenyWriteExclusiveRangeOffset(tableDefPage);
            int ownIndex = lf.Slot - 1;
            for (int attempt = 0; ; attempt++)
            {
                NativeRangeAcquireResult res = adapter.Acquire(CreateLockFileRequest(intentOffset, 1UL, NativeLockMode.Exclusive));
                if (res.Granted && res.Grant is not null)
                {
                    bool denyClear = TryProbeBandExcludingSlot(adapter, denyBandStart, CompanionLockOffsets.MaxSlots, ownIndex);
                    adapter.Release(res.Grant);
                    if (denyClear)
                    {
                        break;
                    }
                }
                if (attempt >= retries
                    || (fullPath.Length > 0 && SameThreadOsLockTracker.IsHeldByOtherOnCurrentThread(this, fullPath, OsLockKind.TableDenyWrite, tableDefPage)))
                {
                    conflict = ExternalTableLockConflict.InUse;
                    if (lf.TryFindTableLockHolder(tableDefPage, out string? u, out string? m) && u is not null && m is not null)
                    {
                        holderUser = u;
                        holderMachine = m;
                    }
                    else
                    {
                        TryReadExternalLockHolder(out holderUser, out holderMachine);
                    }
                    return false;
                }
                if (delayMs > 0)
                {
                    Thread.Sleep(delayMs);
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Transiently probe the per-slot table-read lock on <paramref name="tableDefPage"/> to verify no peer session
    /// holds an exclusive DDL table lock across all slots
    /// (<c>evidence/r-fix-cat-txn/write-ddl-vs-open-transaction-ddl-first</c> <c>b883d321ff.a1</c> call b:40;
    /// <c>evidence/r-q99-ready-gate/lock-xproc-pessimistic-seechanges-ddl-accdb-mdb</c> <c>b54d52d4a0.a1</c>
    /// calls b:47, b:133: peer <c>SELECT</c> / <c>OpenRecordset</c> fails DAO <c>3261</c> while DML-touched tables
    /// succeed). Immediately releases the probe grant so snapshot/forward-only opens hold no table lock.
    /// </summary>
    public bool TryProbeExternalTableNotExclusivelyLocked(
        ulong tableDefPage,
        LockWaitPolicy waitPolicy,
        out string holderUser,
        out string holderMachine)
    {
        holderUser = "admin";
        holderMachine = LocalMachineName;
        if (Exclusive || tableDefPage == 0)
        {
            return true;
        }
        ICompanionLockFile? lf;
        INativeRangeAdapter? adapter;
        string fullPath;
        lock (_nativeLockGate)
        {
            if (_lockFile is null || _nativeLocks is null)
            {
                return ReadOnly;
            }
            if (_tableExclusiveLocks.ContainsKey(tableDefPage) || _tableOpenLocks.ContainsKey(tableDefPage))
            {
                return true;
            }
            lf = _lockFile;
            adapter = _nativeLocks;
            fullPath = _fullPath;
        }
        ulong readOffset = CompanionLockOffsets.TableReadLockOffset(tableDefPage, lf.Slot);
        int retries = Math.Max(0, waitPolicy.Retries);
        int delayMs = Math.Max(0, (int)waitPolicy.Delay.TotalMilliseconds);
        for (int attempt = 0; ; attempt++)
        {
            NativeRangeAcquireResult res = adapter.Acquire(CreateLockFileRequest(readOffset, 1UL, NativeLockMode.Exclusive));
            if (res.Granted && res.Grant is not null)
            {
                adapter.Release(res.Grant);
                return true;
            }
            if (attempt >= retries
                || (fullPath.Length > 0 && SameThreadOsLockTracker.IsHeldByOtherOnCurrentThread(this, fullPath, OsLockKind.TableExclusive, tableDefPage)))
            {
                if (lf.TryFindTableLockHolder(tableDefPage, out string? u, out string? m) && u is not null && m is not null)
                {
                    holderUser = u;
                    holderMachine = m;
                }
                else
                {
                    TryReadExternalLockHolder(out holderUser, out holderMachine);
                }
                return false;
            }
            if (delayMs > 0)
            {
                Thread.Sleep(delayMs);
            }
        }
    }

    /// <summary>
    /// Refresh a single local table's TableDef chain (and its metadata/index pages if schema/index DDL modified the
    /// TableDef on disk) before opening a new recordset on a shared session without disturbing cached data pages or
    /// held <c>TableDef</c>/<c>QueryDef</c> descriptors (<c>evidence/r-lock-3-4-txn/read-schema-index-held-cursor</c>
    /// <c>8acc9e0d99.a1</c> calls 33-46; <c>evidence/r-lock-3-4-txn/read-schema-held-descriptors</c>
    /// <c>f506c177f9.a1</c> call 74). Sets <paramref name="tableDefMissing"/> when a peer dropped the table at
    /// <paramref name="tableDefPage"/> while this session's catalog stayed cached (failing DAO <c>3011</c>).
    /// </summary>
    public bool RefreshTableDefForOpen(uint tableDefPage, string tableName, out bool tableDefMissing)
    {
        tableDefMissing = false;
        if (Exclusive || _file is not { } file || tableDefPage == 0)
        {
            return false;
        }
        ulong diskExtent = Math.Max(_extentPages, _fileCoordinator?.DiskExtentPages ?? 0UL);
        bool externalWriteDetected = DetectExternalOsWrite(file, ref diskExtent);
        bool hasPendingExternal = externalWriteDetected || TrySnapshotPendingExternalRefreshEpoch(out _);
        bool hasInProcessExternal = false;
        if (_fileCoordinator is not null)
        {
            hasInProcessExternal = _fileCoordinator.IsTableExternallyDropped(this, tableName)
                || (_fileCoordinator.HasAnyPendingExternalPages(this)
                    && (HasPendingExternalCatalogWrites()
                        || (!hasPendingExternal && _fileCoordinator.HasPendingExternalPages(this, CollectResidentTableDefSegmentPages(tableDefPage)))));
        }
        if (!hasPendingExternal && !hasInProcessExternal)
        {
            return false;
        }
        if (diskExtent > _extentPages)
        {
            _extentPages = diskExtent;
            Cache.NoteExtent(diskExtent);
            _relationshipContext = null;
        }

        if (_fileCoordinator is not null && _fileCoordinator.IsTableExternallyDropped(this, tableName))
        {
            tableDefMissing = true;
            return false;
        }

        // Probe on-disk MSysObjects via a short-lived read-only cache (zero mutation of this.Cache or this.Catalog)
        // when catalog writes occurred externally so a dropped (or dropped-and-recreated) table at tableDefPage
        // reports tableDefMissing = true while held TableDef/QueryDef descriptors stay untouched.
        if (hasPendingExternal || HasPendingExternalCatalogWrites())
        {
            IPageSource diskSource = _encryptedFile ?? (IPageSource)new FilePageSource(file, (uint)Format.PageSize, LargeFileMode.LargeFileMaxPageNumber, ExtentPolicy);
            var probeCache = new PageCache(diskSource, file.Incarnation, Format.PageSize, 32);
            if (CatalogBootstrap.Open(probeCache, Format, PageCount, out _, readProperties: false) is { } diskCatalog)
            {
                CatalogEntry? cachedEntry = Catalog.LocalTables(Format)
                    .FirstOrDefault(e => e.Id == (int)tableDefPage && string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
                CatalogEntry? diskEntry = diskCatalog.LocalTables(Format)
                    .FirstOrDefault(e => e.Id == (int)tableDefPage && string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
                if (diskEntry is null
                    || (cachedEntry?.DateCreateBits is ulong cachedCreate && diskEntry.DateCreateBits is ulong diskCreate && diskCreate != cachedCreate))
                {
                    tableDefMissing = true;
                    return false;
                }
            }
        }

        // A-04 §6.6 (N6): capture ALL resident TableDef segment pages (not only segment 0) before refresh so
        // D-LARGE-5 UsageMap relocations or schema edits on continuation pages 2+ are always detected by peers.
        List<(uint Page, byte[] Bytes)>? beforeSegments = CaptureResidentTableDefChain(tableDefPage);

        bool refreshed = RefreshTableDefChain(tableDefPage);
        List<(uint Page, byte[] Bytes)>? afterSegments = ReadTableDefChainPages(tableDefPage);
        if (afterSegments is null || afterSegments.Count == 0)
        {
            tableDefMissing = true;
            return false;
        }

        // Only refresh usage-map and physical-index pages when TableDef schema/index bytes past the 0x18 header
        // counters on segment 0 OR any continuation segment (1..N-1) actually changed (peer DDL or D-LARGE-5 map
        // relocation), leaving DML-only row-count updates untouched so cached data pages keep dbPageTimeout staleness.
        bool schemaBytesChanged = beforeSegments is null
            ? refreshed
            : !TableDefChainsSchemaEqual(beforeSegments, afterSegments);
        if (!schemaBytesChanged)
        {
            return refreshed;
        }

        if (Catalog.LocalTables(Format).FirstOrDefault(e => e.Id == (int)tableDefPage) is { } entry
            && Definition(entry, out _) is { } table)
        {
            var metaPages = CollectTableMetadataPages(table);
            RefreshExternallyModifiedPages(metaPages);

            var source = new PageSource(Cache);
            var indirectBitmapPages = new HashSet<ulong>();
            CollectUsageMapBitmapPages(source, table.OwnedMap, indirectBitmapPages);
            CollectUsageMapBitmapPages(source, table.FreeMap, indirectBitmapPages);
            foreach (PhysicalIndex ix in table.PhysicalIndexes)
            {
                if (ix.OwnedMap.Page != 0)
                {
                    CollectUsageMapBitmapPages(source, ix.OwnedMap, indirectBitmapPages);
                }
            }
            if (indirectBitmapPages.Count > 0)
            {
                RefreshExternallyModifiedPages(indirectBitmapPages);
            }

            var indexMaps = new List<ValidatedMapDeclaration>();
            foreach (PhysicalIndex ix in table.PhysicalIndexes)
            {
                if (ix.OwnedMap.Page != 0 && UsageMaps.ReadValidated(source, Format, ix.OwnedMap, PageCount, out _) is { } ixDecl)
                {
                    indexMaps.Add(ixDecl);
                }
            }
            if (indexMaps.Count > 0)
            {
                RefreshExternallyModifiedPagesMatchingMaps(source, indexMaps);
            }
            RetireEditContext(entry.Id);
        }
        return true;
    }

    private List<ulong> CollectResidentTableDefSegmentPages(uint firstPage)
    {
        var pages = new List<ulong> { firstPage };
        uint cur = firstPage;
        for (int i = 0; i < 64 && cur != 0; i++)
        {
            if (!Cache.IsPageResident(cur))
            {
                break;
            }
            using PagePin? pin = Cache.Pin(cur).Pin;
            if (pin is null || pin.Bytes.Length != Format.PageSize || pin.Bytes[Format.DataPage.Kind.Offset] != 0x02)
            {
                break;
            }
            uint next = (uint)Format.TableDef.NextPage.Read(pin.Bytes);
            if (next == 0 || pages.Contains(next))
            {
                break;
            }
            pages.Add(next);
            cur = next;
        }
        return pages;
    }

    private List<(uint Page, byte[] Bytes)>? CaptureResidentTableDefChain(uint firstPage)
    {
        if (!Cache.IsPageResident(firstPage))
        {
            return null;
        }
        var segments = new List<(uint Page, byte[] Bytes)>();
        uint cur = firstPage;
        for (int i = 0; i < 64 && cur != 0; i++)
        {
            if (!Cache.IsPageResident(cur))
            {
                return null;
            }
            using PagePin? pin = Cache.Pin(cur).Pin;
            if (pin is null || pin.Bytes.Length != Format.PageSize || pin.Bytes[Format.DataPage.Kind.Offset] != 0x02)
            {
                return null;
            }
            byte[] copy = pin.Bytes.ToArray();
            segments.Add((cur, copy));
            uint next = (uint)Format.TableDef.NextPage.Read(copy);
            if (next == 0)
            {
                break;
            }
            cur = next;
        }
        return segments;
    }

    private List<(uint Page, byte[] Bytes)>? ReadTableDefChainPages(uint firstPage)
    {
        var segments = new List<(uint Page, byte[] Bytes)>();
        uint cur = firstPage;
        for (int i = 0; i < 64 && cur != 0; i++)
        {
            using PagePin? pin = Cache.Pin(cur).Pin;
            if (pin is null || pin.Bytes.Length != Format.PageSize || pin.Bytes[Format.DataPage.Kind.Offset] != 0x02)
            {
                return null;
            }
            byte[] copy = pin.Bytes.ToArray();
            segments.Add((cur, copy));
            uint next = (uint)Format.TableDef.NextPage.Read(copy);
            if (next == 0)
            {
                break;
            }
            cur = next;
        }
        return segments;
    }

    private static bool TableDefChainsSchemaEqual(List<(uint Page, byte[] Bytes)> before, List<(uint Page, byte[] Bytes)> after)
    {
        if (before.Count != after.Count)
        {
            return false;
        }
        for (int i = 0; i < before.Count; i++)
        {
            if (before[i].Page != after[i].Page)
            {
                return false;
            }
            int startOffset = i == 0 ? 0x18 : 0x04;
            if (!before[i].Bytes.AsSpan(startOffset).SequenceEqual(after[i].Bytes.AsSpan(startOffset)))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Return the first candidate data page listed in <paramref name="table"/>'s <see cref="TableDefinition.FreeMap"/>
    /// (reading through <paramref name="overlay"/> when inside an explicit transaction) so <c>Recordset.AddNew</c>+
    /// <c>Update</c> can acquire and hold an external <c>.laccdb</c>/<c>.ldb</c> page lock on the target append page
    /// (<c>evidence/r-lock-3-4-txn/write-alloc-counter-rollback</c> <c>e2ab27fc67.a1</c> calls a:15, b:13, a:23, b:28).
    /// </summary>
    public bool TryFindFirstFreeDataPage(TableDefinition table, PrivateOverlay? overlay, out ulong pageNumber)
    {
        pageNumber = 0;
        if (table.FreeMap.Page == 0)
        {
            return false;
        }
        var source = new PageSource(Cache, overlay);
        ulong extent = overlay is null ? PageCount : PageAllocator.ExtentOf(Cache, PageCount, overlay);
        RowLocator effectiveFree = UsageMapRelocator.ResolveEffectiveMapLocator(table, table.FreeMap, Cache, Format, overlay, edits: null);
        if (UsageMaps.TryFirstPage(source, Format, effectiveFree, extent, out uint firstFree, out _))
        {
            pageNumber = firstFree;
            return pageNumber != 0;
        }
        return false;
    }
}

/// <summary>
/// Wraps an <see cref="IPublicationTarget"/> so every disk write performed through the returned
/// <see cref="IPositionedFile"/> is attributed to <paramref name="locker"/> in
/// <see cref="InProcessFileCoordinator.RecordDiskWrite"/>, preventing sibling DAO Workspaces sharing one
/// <see cref="ComDatabaseSession"/> from conflating or prematurely dropping cross-engine lock-conflict watchers.
/// </summary>
public sealed class LockerAttributedPublicationTarget(IPublicationTarget inner, LockerId locker) : IPublicationTarget
{
    public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure) =>
        inner.Writable(cache, pages, out failure) is { } file
            ? new LockerAttributedFile(file, locker)
            : null;

    public bool IsExclusiveSession(PageCache cache) => inner.IsExclusiveSession(cache);

    public bool IsSecondaryCommitSlot(PageCache cache) => inner.IsSecondaryCommitSlot(cache);

    public LargeFileSealOutcome? TryAutoSealLargeFileMode(PageCache cache) => inner.TryAutoSealLargeFileMode(cache);

    private sealed class LockerAttributedFile(IPositionedFile inner, LockerId locker) : IPositionedFile, IWriteBatchPositionedFile
    {
        public ulong Incarnation => inner.Incarnation;

        public FileIdentity Identity => inner.Identity;

        public void BeginWriteBatch() => (inner as IWriteBatchPositionedFile)?.BeginWriteBatch();

        public void EndWriteBatch()
        {
            if (inner is not IWriteBatchPositionedFile batch)
            {
                return;
            }
            LockerId? previous = ComDatabaseSession.SwapActiveWriteLocker(locker);
            try
            {
                batch.EndWriteBatch();
            }
            finally
            {
                ComDatabaseSession.RestoreActiveWriteLocker(previous);
            }
        }

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default) =>
            inner.ReadAt(offset, buffer, cancellation);

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            LockerId? previous = ComDatabaseSession.SwapActiveWriteLocker(locker);
            try
            {
                return inner.WriteAt(offset, buffer, cancellation);
            }
            finally
            {
                ComDatabaseSession.RestoreActiveWriteLocker(previous);
            }
        }

        public FileOperationResult Flush()
        {
            LockerId? previous = ComDatabaseSession.SwapActiveWriteLocker(locker);
            try
            {
                return inner.Flush();
            }
            finally
            {
                ComDatabaseSession.RestoreActiveWriteLocker(previous);
            }
        }

        public ulong GetExtent() => inner.GetExtent();

        public FileOperationResult SetExtent(ulong extent) => inner.SetExtent(extent);

        public void Dispose()
        {
            // Borrowed handle owned by ComDatabaseSession.
        }
    }
}
