using CalcDb.Format;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Isam;

/// <summary>Classification of an external OS companion lock-file table conflict for <see cref="NativeCompanionSession"/>.</summary>
public enum CompanionTableLockConflict
{
    None,
    Exclusive,
    InUse,
}

/// <summary>
/// Portable native shared database session (<c>W-12/portable-companion-session</c>, <c>H-01</c>, <c>H5</c>;
/// <c>II-09 §§3, 20–28</c>): wires an <see cref="IPositionedFile"/> database file, optional
/// <see cref="ICompanionLockFile"/> and <see cref="INativeRangeAdapter"/>, <see cref="PageCache"/>,
/// <see cref="TransactionCoordinator"/>, companion byte-range locks (page write, table open, table exclusive),
/// and wrap-aware Page 0 commit-counter peer-change detection (<see cref="CommitCounterMath"/>,
/// <c>0xFFFF -&gt; 0x0100</c>) with zero platform-specific file or OS dependencies.
/// <para>
/// Runs identically over <c>CalcDb.Storage.Windows</c> (<c>WindowsFile</c> + <c>LockFile</c> + <c>LockFileEx</c>)
/// and <c>CalcDb.Storage.Linux</c> (<c>PosixFile</c> + <c>PosixLockFile</c> + <c>F_OFD_SETLK</c>).
/// Enforces the Wave 206 fail-closed invariant (<c>BUG-PEER-LOCK-ADMISSION</c>): non-exclusive writable sessions
/// MUST hold a live <see cref="ICompanionLockFile"/> and <see cref="INativeRangeAdapter"/>.
/// </para>
/// </summary>
public sealed class NativeCompanionSession : IPublicationTarget, IDisposable
{
    private static long s_lockers;

    private readonly IPositionedFile _databaseFile;
    private readonly ICompanionLockFile? _lockFile;
    private readonly INativeRangeAdapter? _nativeLocks;
    private readonly FileExtentPolicy _extentPolicy;
    private readonly Func<IPositionedFile, bool>? _readHasLargeModeProperty;
    private readonly bool _ownsHandles;
    private readonly Lock _nativeLockGate = new();
    private readonly Lock _refreshGate = new();

    private readonly Dictionary<ulong, (int ReadRefCount, int IntentRefCount, NativeGrant? ReadGrant, NativeGrant? IntentGrant)> _tableOpenLocks = [];
    private readonly Dictionary<ulong, (int RefCount, NativeGrant Grant)> _tableExclusiveLocks = [];
    private readonly Dictionary<ulong, (int RefCount, NativeGrant Grant)> _pageWriteLocks = [];
    private ulong _nextLockRequestId;

    private ulong _extentPages;
    private byte[] _lastObservedPage0;
    private Page0CommitCounters _lastObservedCounters;
    private long _localWriteGeneration;
    private volatile string? _quarantineReason;
    private int _disposed;

    private NativeCompanionSession(
        IPositionedFile databaseFile,
        ICompanionLockFile? lockFile,
        INativeRangeAdapter? nativeLocks,
        FileExtentPolicy extentPolicy,
        PageCache cache,
        TransactionCoordinator transactions,
        FileProfile profile,
        DatabaseHeader header,
        LargeFileAdmissionDecision largeFileAdmission,
        ulong extentPages,
        byte[] initialPage0,
        Page0CommitCounters initialCounters,
        bool readOnly,
        bool exclusive,
        LockerId locker,
        bool ownsHandles,
        Func<IPositionedFile, bool>? readHasLargeModeProperty)
    {
        _databaseFile = databaseFile;
        _lockFile = lockFile;
        _nativeLocks = nativeLocks;
        _extentPolicy = extentPolicy;
        _readHasLargeModeProperty = readHasLargeModeProperty;
        Cache = cache;
        Transactions = transactions;
        Profile = profile;
        Header = header;
        LargeFileAdmission = largeFileAdmission;
        _extentPages = extentPages;
        _lastObservedPage0 = initialPage0;
        _lastObservedCounters = initialCounters;
        ReadOnly = readOnly;
        Exclusive = exclusive;
        Locker = locker;
        _ownsHandles = ownsHandles;
    }

    public IPositionedFile DatabaseFile => _databaseFile;

    public ICompanionLockFile? LockFile => _lockFile;

    public FileExtentPolicy ExtentPolicy => _extentPolicy;

    public PageCache Cache { get; }

    public TransactionCoordinator Transactions { get; }

    public FileProfile Profile { get; private set; }

    public FormatDescriptor Format => Profile.Descriptor;

    public DatabaseHeader Header { get; private set; }

    public LargeFileAdmissionDecision LargeFileAdmission { get; private set; }

    public LargeFileState LargeFileState => LargeFileAdmission.State;

    public bool ReadOnly { get; }

    public bool Exclusive { get; }

    public LockerId Locker { get; }

    /// <summary>True when this non-exclusive session holds a live <see cref="ICompanionLockFile"/> and <see cref="INativeRangeAdapter"/>.</summary>
    public bool HasExternalLockFile =>
        Volatile.Read(ref _disposed) == 0 && !Exclusive && _lockFile is not null && _nativeLocks is not null;

    /// <summary>Probe whether companion lock slot <paramref name="slot"/> is actively held by a CalcDb peer (<c>0x6000_0100 + slot</c>, A-04 §4.3).</summary>
    public bool IsSlotHeldByCalcDb(int slot) =>
        Volatile.Read(ref _disposed) == 0 && _lockFile is { } lf && lf.IsSlotHeldByCalcDb(slot);

    /// <summary>Current database extent in pages (the maximum of the last observed disk extent and cache-allocated pages).</summary>
    public ulong PageCount
    {
        get
        {
            ulong diskExtent;
            lock (_refreshGate)
            {
                diskExtent = _extentPages;
            }
            return Math.Max(diskExtent, Cache.KnownExtentPages);
        }
    }

    /// <summary>Last observed Page 0 commit-counter snapshot (<c>0x0E00</c>/<c>0x0E02</c>/<c>0x0E04</c>).</summary>
    public Page0CommitCounters LastObservedCounters
    {
        get
        {
            lock (_refreshGate)
            {
                return _lastObservedCounters;
            }
        }
    }

    /// <summary>
    /// Open a <see cref="NativeCompanionSession"/> over platform-opened <paramref name="handles"/>.
    /// On failure, <paramref name="session"/> is null and caller retains ownership of <paramref name="handles"/>.
    /// </summary>
    public static bool TryOpen(
        CompanionSessionHandles handles,
        out NativeCompanionSession? session,
        out string? failure,
        int cachePages = 256,
        LocalLockManager? localLocks = null,
        LockerId? locker = null,
        bool ownsHandles = true,
        Func<IPositionedFile, bool>? readHasLargeModeProperty = null)
    {
        ArgumentNullException.ThrowIfNull(handles);
        return TryOpen(
            handles.DatabaseFile,
            handles.LockFile,
            handles.ReadOnly,
            handles.Exclusive,
            out session,
            out failure,
            cachePages,
            localLocks,
            locker,
            ownsHandles,
            readHasLargeModeProperty);
    }

    /// <summary>
    /// Open a <see cref="NativeCompanionSession"/> over an open <paramref name="databaseFile"/> and optional
    /// <paramref name="lockFile"/>. Non-exclusive writable opens fail closed when <paramref name="lockFile"/> is null.
    /// On failure, <paramref name="session"/> is null and caller-supplied handles are not disposed.
    /// </summary>
    public static bool TryOpen(
        IPositionedFile databaseFile,
        ICompanionLockFile? lockFile,
        bool readOnly,
        bool exclusive,
        out NativeCompanionSession? session,
        out string? failure,
        int cachePages = 256,
        LocalLockManager? localLocks = null,
        LockerId? locker = null,
        bool ownsHandles = true,
        Func<IPositionedFile, bool>? readHasLargeModeProperty = null)
    {
        ArgumentNullException.ThrowIfNull(databaseFile);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cachePages);

        session = null;
        failure = null;

        if (!exclusive && !readOnly && lockFile is null)
        {
            failure = "Non-exclusive writable NativeCompanionSession requires a live ICompanionLockFile (BUG-PEER-LOCK-ADMISSION).";
            return false;
        }

        ulong extentBytes = databaseFile.GetExtent();
        byte[] page0 = new byte[FormatDescriptor.Jet4Family.PageSize];
        if (extentBytes < (ulong)page0.Length)
        {
            failure = $"Database file extent {extentBytes} bytes is smaller than page 0 ({page0.Length} bytes).";
            return false;
        }

        TransferReceipt read0 = databaseFile.ReadAt(0, page0);
        if (read0.Status != TransferStatus.Complete || read0.ProvenPrefixBytes < (ulong)page0.Length)
        {
            failure = $"Failed to read page 0 from database file (status={read0.Status}, bytes={read0.ProvenPrefixBytes}).";
            return false;
        }

        ProfileRefusal refusal = ProfileSelector.Select(page0, out FileProfile? profile);
        if (refusal != ProfileRefusal.None || profile is null)
        {
            failure = $"Unsupported or unrecognized database format on page 0 ({refusal}).";
            return false;
        }

        if (!DatabaseHeader.TryDecode(page0, profile.Descriptor, out DatabaseHeader? header, out string? decodeFailure) || header is null)
        {
            failure = decodeFailure ?? "Failed to decode database header on page 0.";
            return false;
        }

        DatabaseProtectionInfo? protection = DatabaseProtection.Inspect(page0, profile.Descriptor);
        if (protection is not null && protection.Kind != DatabaseProtectionKind.None)
        {
            failure = $"Protected/encrypted database ({protection.Kind}) requires an authenticated cipher wrapper before opening NativeCompanionSession.";
            return false;
        }

        ulong extentPages = extentBytes / (ulong)profile.Descriptor.PageSize;
        bool hasLargeModeProp = readHasLargeModeProperty is not null && readHasLargeModeProperty(databaseFile);
        LargeFileAdmissionDecision admissionDecision = LargeFileAdmissionPolicy.Evaluate(
            page0,
            extentPages,
            hasLargeModeProperty: hasLargeModeProp,
            profile.Descriptor);
        if (!admissionDecision.IsProfileAdmitted || extentPages > LargeFileMode.LargeFileMaxPages)
        {
            failure = admissionDecision.FailureDetail ?? $"Database extent {extentPages} pages is refused by LargeFileAdmissionPolicy.";
            return false;
        }
        if (admissionDecision.State == LargeFileState.UnsealedOversizedRecovery && !readOnly && !exclusive)
        {
            // Astra C1 (LFM-OVER2G): never admit an unsealed oversized file for ordinary shared RW mutation.
            failure = admissionDecision.FailureDetail ?? "UnsealedOversizedRecovery: ordinary shared read-write open refused until exclusively sealed.";
            return false;
        }
        if (admissionDecision.State == LargeFileState.UnsealedOversizedRecovery && !readOnly && !admissionDecision.AllowsExclusiveRecoveryAndSeal)
        {
            failure = admissionDecision.FailureDetail ?? "UnsealedOversizedRecovery: file does not allow exclusive recovery sealing.";
            return false;
        }

        INativeRangeAdapter? adapter = null;
        if (!exclusive && lockFile is not null)
        {
            adapter = lockFile.CreateRangeAdapter("session", disposeLockFileWithAdapter: false);
            if (!readOnly && adapter is null)
            {
                failure = "ICompanionLockFile.CreateRangeAdapter returned null for a writable shared session.";
                return false;
            }
        }

        try
        {
            Page0CommitCounters counters = Page0CommitCounters.Read(page0, profile.Descriptor);
            ulong initialMaxExtentBytes = profile.IsAce && (profile.IsLargeFileSealed || extentPages > LargeFileMode.StandardMaxPages)
                ? LargeFileMode.LargeFileMaxExtentBytes
                : LargeFileMode.StandardMaxExtentBytes;
            var extentPolicy = new FileExtentPolicy(initialMaxExtentBytes);
            var pageSource = new FilePageSource(databaseFile, (uint)profile.Descriptor.PageSize, LargeFileMode.LargeFileMaxPageNumber, extentPolicy);
            var cache = new PageCache(pageSource, databaseFile.Incarnation, profile.Descriptor.PageSize, cachePages, locks: localLocks);
            cache.NoteExtent(extentPages);

            LockerId effectiveLocker = locker ?? new LockerId((ulong)Interlocked.Increment(ref s_lockers));
            var transactions = new TransactionCoordinator(effectiveLocker)
            {
                WaitPolicy = LockWaitPolicy.NoWait,
            };

            var created = new NativeCompanionSession(
                databaseFile,
                lockFile,
                adapter,
                extentPolicy,
                cache,
                transactions,
                profile,
                header,
                admissionDecision,
                extentPages,
                page0,
                counters,
                readOnly,
                exclusive,
                effectiveLocker,
                ownsHandles,
                readHasLargeModeProperty);

            if (!readOnly)
            {
                transactions.Publisher = created;
            }

            session = created;
            return true;
        }
        catch (Exception ex)
        {
            if (adapter is IDisposable disposableAdapter)
            {
                disposableAdapter.Dispose();
            }
            failure = ex.Message;
            return false;
        }
    }

    /// <summary>Read the user and machine name of another active session in the companion lock file.</summary>
    public bool TryReadOtherActiveHolder(out string? user, out string? machine)
    {
        if (Volatile.Read(ref _disposed) == 0 && _lockFile is { } lf)
        {
            return lf.TryReadOtherActiveHolder(out user, out machine);
        }
        user = null;
        machine = null;
        return false;
    }

    /// <summary>
    /// Acquire a ref-counted exclusive companion byte-range write lock on <paramref name="pageNumber"/>
    /// (<see cref="CompanionLockOffsets.PageLockOffset"/>). Fails closed if this non-exclusive writable session
    /// holds no companion lock file or range adapter.
    /// </summary>
    public bool TryAcquirePageWriteLock(
        ulong pageNumber,
        LockWaitPolicy waitPolicy,
        out string holderUser,
        out string holderMachine)
    {
        holderUser = "Admin";
        holderMachine = string.Empty;
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }
        if (Exclusive || ReadOnly)
        {
            return true;
        }

        INativeRangeAdapter adapter;
        lock (_nativeLockGate)
        {
            if (_lockFile is null || _nativeLocks is null)
            {
                return false;
            }
            if (_pageWriteLocks.TryGetValue(pageNumber, out var existing))
            {
                _pageWriteLocks[pageNumber] = (existing.RefCount + 1, existing.Grant);
                return true;
            }
            adapter = _nativeLocks;
        }

        ulong offset = CompanionLockOffsets.PageLockOffset(pageNumber);
        int retries = Math.Max(0, waitPolicy.Retries);
        int delayMs = Math.Max(0, (int)waitPolicy.Delay.TotalMilliseconds);

        for (int attempt = 0; ; attempt++)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }
            NativeRangeAcquireResult res = adapter.Acquire(CreateLockFileRequest(offset, CompanionLockOffsets.PageLockLength, NativeLockMode.Exclusive));
            if (res.Granted && res.Grant is not null)
            {
                lock (_nativeLockGate)
                {
                    if (Volatile.Read(ref _disposed) != 0 || _lockFile is null || _nativeLocks is null)
                    {
                        adapter.Release(res.Grant);
                        return false;
                    }
                    if (_pageWriteLocks.TryGetValue(pageNumber, out var raced))
                    {
                        adapter.Release(res.Grant);
                        _pageWriteLocks[pageNumber] = (raced.RefCount + 1, raced.Grant);
                    }
                    else
                    {
                        _pageWriteLocks[pageNumber] = (1, res.Grant);
                    }
                }
                return true;
            }
            if (attempt >= retries)
            {
                PopulateFallbackHolder(out holderUser, out holderMachine);
                return false;
            }
            if (delayMs > 0)
            {
                Thread.Sleep(delayMs);
            }
        }
    }

    /// <summary>Release one ref-count of the companion page-write lock on <paramref name="pageNumber"/>.</summary>
    public void ReleasePageWriteLock(ulong pageNumber)
    {
        lock (_nativeLockGate)
        {
            if (!_pageWriteLocks.TryGetValue(pageNumber, out var existing))
            {
                return;
            }
            if (existing.RefCount > 1)
            {
                _pageWriteLocks[pageNumber] = (existing.RefCount - 1, existing.Grant);
                return;
            }
            _pageWriteLocks.Remove(pageNumber);
            _nativeLocks?.Release(existing.Grant);
        }
    }

    /// <summary>
    /// Acquire ref-counted per-slot companion table-open locks (<see cref="CompanionLockOffsets.TableReadLockOffset"/>
    /// and optionally <see cref="CompanionLockOffsets.TableWriteIntentLockOffset"/>) on <paramref name="tableDefPage"/>.
    /// </summary>
    public bool TryAcquireTableOpenLock(
        ulong tableDefPage,
        LockWaitPolicy waitPolicy,
        bool readOnly,
        bool isTableType,
        out bool downgradedReadOnly,
        out CompanionTableLockConflict conflict,
        out string holderUser,
        out string holderMachine)
    {
        downgradedReadOnly = false;
        conflict = CompanionTableLockConflict.None;
        holderUser = "Admin";
        holderMachine = string.Empty;
        if (Volatile.Read(ref _disposed) != 0)
        {
            conflict = CompanionTableLockConflict.InUse;
            return false;
        }
        if (Exclusive || tableDefPage == 0)
        {
            return true;
        }

        ICompanionLockFile lf;
        INativeRangeAdapter adapter;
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
                conflict = CompanionTableLockConflict.InUse;
                return false;
            }
            bool alreadyHoldsExclusive = _tableExclusiveLocks.ContainsKey(tableDefPage);
            if (_tableOpenLocks.TryGetValue(tableDefPage, out var existing))
            {
                bool hasRead = existing.ReadGrant is not null || alreadyHoldsExclusive;
                bool hasIntent = !wantIntent || existing.IntentGrant is not null;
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
                    _tableOpenLocks[tableDefPage] = (existing.ReadRefCount + 1, existing.IntentRefCount, existing.ReadGrant, existing.IntentGrant);
                    reservedReadRef = true;
                }
            }
            else
            {
                needReadGrant = !alreadyHoldsExclusive;
                needIntentGrant = wantIntent;
            }
            lf = _lockFile;
            adapter = _nativeLocks;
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
                if (Volatile.Read(ref _disposed) != 0)
                {
                    conflict = CompanionTableLockConflict.InUse;
                    return false;
                }
                NativeRangeAcquireResult readRes = adapter.Acquire(CreateLockFileRequest(readOffset, 1UL, NativeLockMode.Exclusive));
                if (readRes.Granted && readRes.Grant is not null)
                {
                    readGrant = readRes.Grant;
                    break;
                }
                if (attempt >= retries)
                {
                    conflict = CompanionTableLockConflict.Exclusive;
                    PopulateTableHolder(lf, tableDefPage, out holderUser, out holderMachine);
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
            int intentRetries = isTableType ? retries : 0;
            int intentDelayMs = isTableType ? delayMs : 0;
            for (int attempt = 0; ; attempt++)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    if (readGrant is not null)
                    {
                        adapter.Release(readGrant);
                    }
                    if (reservedReadRef)
                    {
                        ReleaseTableOpenLock(tableDefPage, releaseRead: true, releaseIntent: false);
                    }
                    conflict = CompanionTableLockConflict.InUse;
                    return false;
                }
                NativeRangeAcquireResult intentRes = adapter.Acquire(CreateLockFileRequest(intentOffset, 1UL, NativeLockMode.Exclusive));
                if (intentRes.Granted && intentRes.Grant is not null)
                {
                    ulong denyWriteRange = CompanionLockOffsets.TableDenyWriteExclusiveRangeOffset(tableDefPage);
                    if (TryProbeBandExcludingSlot(adapter, denyWriteRange, CompanionLockOffsets.MaxSlots, lf.Slot - 1))
                    {
                        intentGrant = intentRes.Grant;
                        break;
                    }
                    adapter.Release(intentRes.Grant);
                }
                if (attempt >= intentRetries)
                {
                    if (!isTableType)
                    {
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
                        ReleaseTableOpenLock(tableDefPage, releaseRead: true, releaseIntent: false);
                    }
                    conflict = CompanionTableLockConflict.InUse;
                    PopulateTableHolder(lf, tableDefPage, out holderUser, out holderMachine);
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
            if (Volatile.Read(ref _disposed) != 0 || _lockFile is null || _nativeLocks is null)
            {
                if (intentGrant is not null) adapter.Release(intentGrant);
                if (readGrant is not null) adapter.Release(readGrant);
                conflict = CompanionTableLockConflict.InUse;
                return false;
            }
            if (_tableOpenLocks.TryGetValue(tableDefPage, out var raced))
            {
                NativeGrant? finalRead = raced.ReadGrant ?? readGrant;
                if (raced.ReadGrant is not null && readGrant is not null)
                {
                    adapter.Release(readGrant);
                }
                NativeGrant? finalIntent = raced.IntentGrant ?? intentGrant;
                if (raced.IntentGrant is not null && intentGrant is not null)
                {
                    adapter.Release(intentGrant);
                }
                _tableOpenLocks[tableDefPage] = (
                    reservedReadRef ? raced.ReadRefCount : raced.ReadRefCount + 1,
                    acquiredIntent ? raced.IntentRefCount + 1 : raced.IntentRefCount,
                    finalRead,
                    finalIntent);
            }
            else
            {
                _tableOpenLocks[tableDefPage] = (1, acquiredIntent ? 1 : 0, readGrant, intentGrant);
            }
        }

        return true;
    }

    /// <summary>Release one ref-count of companion table-open lock components on <paramref name="tableDefPage"/>.</summary>
    public void ReleaseTableOpenLock(ulong tableDefPage, bool releaseRead = true, bool releaseIntent = true)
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
            }
            if (nextRead == 0 && nextIntent == 0)
            {
                _tableOpenLocks.Remove(tableDefPage);
            }
            else
            {
                _tableOpenLocks[tableDefPage] = (nextRead, nextIntent, readGrant, intentGrant);
            }
        }
    }

    /// <summary>
    /// Acquire a ref-counted exclusive companion table lock across all 255 slots of <paramref name="tableDefPage"/>
    /// (<see cref="CompanionLockOffsets.TableExclusiveRangeOffset"/>) for DDL or exclusive table access.
    /// </summary>
    public bool TryAcquireTableExclusiveLock(
        ulong tableDefPage,
        LockWaitPolicy waitPolicy,
        out bool acquiredLock,
        out string holderUser,
        out string holderMachine)
    {
        acquiredLock = false;
        holderUser = "Admin";
        holderMachine = string.Empty;
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }
        if (Exclusive || ReadOnly || tableDefPage == 0)
        {
            return true;
        }

        ICompanionLockFile lf;
        INativeRangeAdapter adapter;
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
        }

        ulong offset = CompanionLockOffsets.TableExclusiveRangeOffset(tableDefPage);
        int retries = Math.Max(0, waitPolicy.Retries);
        int delayMs = Math.Max(0, (int)waitPolicy.Delay.TotalMilliseconds);

        for (int attempt = 0; ; attempt++)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }
            NativeRangeAcquireResult res = adapter.Acquire(CreateLockFileRequest(offset, CompanionLockOffsets.TableExclusiveRangeLength, NativeLockMode.Exclusive));
            if (res.Granted && res.Grant is not null)
            {
                lock (_nativeLockGate)
                {
                    if (Volatile.Read(ref _disposed) != 0 || _lockFile is null || _nativeLocks is null)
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
                    }
                }
                acquiredLock = true;
                return true;
            }
            if (attempt >= retries)
            {
                PopulateTableHolder(lf, tableDefPage, out holderUser, out holderMachine);
                return false;
            }
            if (delayMs > 0)
            {
                Thread.Sleep(delayMs);
            }
        }
    }

    /// <summary>Release one ref-count of the exclusive companion table lock on <paramref name="tableDefPage"/>.</summary>
    public void ReleaseTableExclusiveLock(ulong tableDefPage)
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
            if (_nativeLocks is { } adapter)
            {
                adapter.Release(existing.Grant);
                // Gate 4 Finding #4: restore per-slot read lock for any table-open hold that deferred ReadGrant while
                // this session held the 255-slot exclusive table lock (mirrors ComDatabaseSession.ReleaseExternalTableExclusiveLock).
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
    /// Transiently probe the per-slot table-read and table-write-intent ranges on <paramref name="tableDefPage"/>
    /// before executing DML writes.
    /// </summary>
    public bool TryProbeTableForWrite(
        ulong tableDefPage,
        LockWaitPolicy waitPolicy,
        out CompanionTableLockConflict conflict,
        out string holderUser,
        out string holderMachine)
    {
        conflict = CompanionTableLockConflict.None;
        holderUser = "Admin";
        holderMachine = string.Empty;
        if (Volatile.Read(ref _disposed) != 0)
        {
            conflict = CompanionTableLockConflict.InUse;
            return false;
        }
        if (Exclusive || tableDefPage == 0)
        {
            return true;
        }

        ICompanionLockFile lf;
        INativeRangeAdapter adapter;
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
                conflict = CompanionTableLockConflict.InUse;
                return false;
            }
            bool hasOwnOpen = _tableOpenLocks.TryGetValue(tableDefPage, out var open);
            checkRead = !_tableExclusiveLocks.ContainsKey(tableDefPage) && !(hasOwnOpen && open.ReadGrant is not null);
            checkIntent = !(hasOwnOpen && open.IntentGrant is not null);
            if (!checkRead && !checkIntent)
            {
                return true;
            }
            lf = _lockFile;
            adapter = _nativeLocks;
        }

        int retries = Math.Max(0, waitPolicy.Retries);
        int delayMs = Math.Max(0, (int)waitPolicy.Delay.TotalMilliseconds);

        if (checkRead)
        {
            ulong readOffset = CompanionLockOffsets.TableReadLockOffset(tableDefPage, lf.Slot);
            for (int attempt = 0; ; attempt++)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    conflict = CompanionTableLockConflict.InUse;
                    return false;
                }
                NativeRangeAcquireResult res = adapter.Acquire(CreateLockFileRequest(readOffset, 1UL, NativeLockMode.Exclusive));
                if (res.Granted && res.Grant is not null)
                {
                    adapter.Release(res.Grant);
                    break;
                }
                if (attempt >= retries)
                {
                    conflict = CompanionTableLockConflict.Exclusive;
                    PopulateTableHolder(lf, tableDefPage, out holderUser, out holderMachine);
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
            ulong denyWriteRange = CompanionLockOffsets.TableDenyWriteExclusiveRangeOffset(tableDefPage);
            for (int attempt = 0; ; attempt++)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    conflict = CompanionTableLockConflict.InUse;
                    return false;
                }
                NativeRangeAcquireResult res = adapter.Acquire(CreateLockFileRequest(intentOffset, 1UL, NativeLockMode.Exclusive));
                if (res.Granted && res.Grant is not null)
                {
                    // II-09 §20 Dekker order: hold 0x5000+s across the slot-excluding 0x6000 probe.
                    bool denyClear = TryProbeBandExcludingSlot(adapter, denyWriteRange, CompanionLockOffsets.MaxSlots, lf.Slot - 1);
                    adapter.Release(res.Grant);
                    if (denyClear)
                    {
                        break;
                    }
                }
                if (attempt >= retries)
                {
                    conflict = CompanionTableLockConflict.InUse;
                    PopulateTableHolder(lf, tableDefPage, out holderUser, out holderMachine);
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
    /// Inspect the backing database file's extent and Page 0 commit counters (<c>0x0E00</c>/<c>0x0E02</c>/<c>0x0E04</c>)
    /// using wrap-aware comparison (<see cref="CommitCounterMath.HasChanged"/> / <see cref="Page0CommitCounters.DiffersFrom"/>,
    /// handling ACCDB <c>0xFFFF -&gt; 0x0100</c> cleanly without raw <c>&lt;</c>/<c>&gt;</c> ordering).
    /// </summary>
    public bool DetectPeerChange(
        out Page0CommitCounters currentCounters,
        out bool countersChanged,
        out bool extentGrew,
        out bool rawPage0Changed)
    {
        return DetectPeerChangeCore(out currentCounters, out countersChanged, out extentGrew, out rawPage0Changed, out _, out _);
    }

    /// <summary>
    /// Refresh clean cached pages from disk when an external peer has advanced Page 0 commit counters (including across
    /// the ACCDB <c>0xFFFF -&gt; 0x0100</c> wrap boundary), modified Page 0 bytes, or grown the file extent.
    /// Returns <see langword="true"/> when a peer change was detected and <see cref="PageCache.RefreshFromFile"/> ran.
    /// </summary>
    public bool RefreshIfPeerChanged(IReadOnlyCollection<ulong>? pages = null)
    {
        if (Volatile.Read(ref _disposed) != 0 || Exclusive)
        {
            return false;
        }

        long localGenBefore;
        lock (_refreshGate)
        {
            localGenBefore = _localWriteGeneration;
        }

        if (!DetectPeerChangeCore(out Page0CommitCounters currentCounters, out _, out _, out _, out ulong diskExtentPages, out byte[]? diskPage0))
        {
            return false;
        }

        Cache.NoteExtent(diskExtentPages);

        ExternalInvalidationReceipt receipt = Cache.RefreshFromFile(pages);
        if (receipt.SessionClosed)
        {
            return false;
        }

        // Gate 4 Finding #6: monotonically adopt a newly sealed Page 0 or oversized extent into Profile/ExtentPolicy
        // even on targeted-page refreshes (pages != null) so subsequent pins of pages >= 524,288 succeed immediately.
        if (diskPage0 is not null)
        {
            lock (_refreshGate)
            {
                if (_localWriteGeneration == localGenBefore)
                {
                    RefreshProfileAndPolicyFromPage0Locked(diskPage0, Math.Max(_extentPages, diskExtentPages));
                }
            }
        }

        // Advance the last-observed baseline and extent only on a complete full-cache refresh with no skipped active
        // loads and no concurrent local writes during the refresh (Gate 4 Finding #8).
        if (pages is null && receipt.SkippedActiveLoadPages.Count == 0 && diskPage0 is not null)
        {
            lock (_refreshGate)
            {
                if (_localWriteGeneration == localGenBefore)
                {
                    if (diskExtentPages > _extentPages)
                    {
                        _extentPages = diskExtentPages;
                    }
                    _lastObservedPage0 = diskPage0;
                    _lastObservedCounters = currentCounters;
                    RefreshProfileAndPolicyFromPage0Locked(diskPage0, _extentPages);
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Execute monotonic Phase 1 Page 0 sealing (<see cref="LargeFileSealStateMachine"/>, A-04 §4.3, <c>Astra C2</c>)
    /// on an already-exclusive writable <see cref="NativeCompanionSession"/> (or when <paramref name="hasLargeModeProperty"/>
    /// is verified via <paramref name="readHasLargeModeProperty"/>). Updates <see cref="Profile"/>, <see cref="Header"/>,
    /// <see cref="LargeFileAdmission"/>, <see cref="ExtentPolicy"/>, and <see cref="Cache"/> monotonically on success.
    /// </summary>
    public LargeFileSealOutcome TrySealExclusive(
        Func<IPositionedFile, bool> readHasLargeModeProperty,
        bool allowUnsealedOversizedRecoverySeal = false)
    {
        ArgumentNullException.ThrowIfNull(readHasLargeModeProperty);
        var ops = new ExclusiveSessionSealOperations(this, readHasLargeModeProperty);
        var sm = new LargeFileSealStateMachine(Format);
        LargeFileSealOutcome outcome = sm.Execute(ops, allowUnsealedOversizedRecoverySeal);
        // Gate 4 Finding #3: quarantine and close ordinary PageCache admission on uncertain or post-seal failure.
        if (outcome.RequiresQuarantine
            || outcome.Kind is LargeFileSealOutcomeKind.SharedReopenFailedAfterSeal or LargeFileSealOutcomeKind.RebaseFailedAfterSeal)
        {
            _quarantineReason = outcome.Detail ?? "Page 0 seal flush outcome is uncertain or rebase failed; session quarantined.";
            Cache.CloseOrdinaryAdmission();
        }
        return outcome;
    }

    public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
    {
        failure = null;
        if (Volatile.Read(ref _disposed) != 0)
        {
            failure = "NativeCompanionSession is disposed.";
            return null;
        }
        if (_quarantineReason is { } quarantine)
        {
            failure = quarantine;
            return null;
        }
        if (ReadOnly)
        {
            failure = "NativeCompanionSession is read-only.";
            return null;
        }
        if (LargeFileState == LargeFileState.UnsealedOversizedRecovery)
        {
            failure = LargeFileAdmission.FailureDetail
                ?? "UnsealedOversizedRecovery: ordinary writes are refused until Page 0 bit 0x80 is explicitly sealed.";
            return null;
        }
        if (!Exclusive && (_lockFile is null || _nativeLocks is null))
        {
            failure = "Non-exclusive writable NativeCompanionSession requires a live ICompanionLockFile and INativeRangeAdapter (BUG-PEER-LOCK-ADMISSION).";
            return null;
        }
        return new LocalWriteTrackingFile(this, _databaseFile);
    }

    public bool IsExclusiveSession(PageCache cache) => Exclusive;

    public bool IsSecondaryCommitSlot(PageCache cache) => false;

    /// <summary>
    /// Automatic <c>LargeCapable -&gt; LargeActive</c> Phase 1 Page 0 seal on <c>DAO 3049</c>
    /// (<see cref="Edit.MutationError.DatabaseSizeLimit"/>) crossing (<c>A-04 §4.3</c>, <c>PRD-v1.2-04</c>).
    /// Returns <see langword="null"/> unless this session is strictly in <see cref="LargeFileState.LargeCapable"/>
    /// (never triggers on <c>Standard</c>, Jet 4 MDB, already <c>LargeActive</c>, or
    /// <c>UnsealedOversizedRecovery</c>).
    /// </summary>
    public LargeFileSealOutcome? TryAutoSealLargeFileMode(PageCache cache)
    {
        if (!ReferenceEquals(cache, Cache)
            || Volatile.Read(ref _disposed) != 0
            || ReadOnly
            || !Profile.IsAce
            || Profile.IsLargeFileSealed
            || LargeFileState != LargeFileState.LargeCapable)
        {
            return null;
        }
        Func<IPositionedFile, bool> probe = _readHasLargeModeProperty ?? (static _ => false);
        return TrySealExclusive(probe, allowUnsealedOversizedRecoverySeal: false);
    }

    /// <summary>
    /// Execute a DML/DDL compilation or publication action with one-shot automatic
    /// <c>LargeCapable -&gt; LargeActive</c> Page 0 seal retry when the first attempt fails strictly with
    /// <see cref="Edit.MutationError.DatabaseSizeLimit"/> (<c>DAO 3049</c>; <c>A-04 §4.3</c>, <c>T-LARGE-04</c>,
    /// <c>T-LARGE-18</c>).
    /// </summary>
    public T ExecuteWithAutoSealRetry<T>(
        Func<T> action,
        Func<T, Edit.MutationError?> getError,
        Func<Edit.MutationError?, string?, T> onSealFailure)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(getError);
        ArgumentNullException.ThrowIfNull(onSealFailure);

        T result = action();
        if (getError(result) is { Number: Edit.MutationError.DatabaseSizeLimit } sizeLimitErr)
        {
            if (Transactions.TryAutoSealOnSizeLimit(Cache, sizeLimitErr, out Edit.MutationError? sealErr, out Edit.MutationOpen sealOpen, out string? sealDetail))
            {
                return action();
            }
            if (sealErr is not null || sealOpen != Edit.MutationOpen.None)
            {
                return onSealFailure(sealErr, sealDetail);
            }
        }
        return result;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Exception? firstFailure = null;
        lock (_nativeLockGate)
        {
            if (_nativeLocks is { } adapter)
            {
                foreach (var entry in _pageWriteLocks.Values)
                {
                    adapter.Release(entry.Grant);
                }
                foreach (var entry in _tableExclusiveLocks.Values)
                {
                    adapter.Release(entry.Grant);
                }
                foreach (var entry in _tableOpenLocks.Values)
                {
                    if (entry.IntentGrant is not null)
                    {
                        adapter.Release(entry.IntentGrant);
                    }
                    if (entry.ReadGrant is not null)
                    {
                        adapter.Release(entry.ReadGrant);
                    }
                }
            }
            _pageWriteLocks.Clear();
            _tableExclusiveLocks.Clear();
            _tableOpenLocks.Clear();
        }

        try
        {
            Transactions.Dispose();
        }
        catch (Exception ex)
        {
            firstFailure = ex;
        }

        if (_nativeLocks is IDisposable disposableAdapter)
        {
            try
            {
                disposableAdapter.Dispose();
            }
            catch (Exception ex)
            {
                firstFailure = firstFailure is null ? ex : new AggregateException(firstFailure, ex);
            }
        }

        if (_ownsHandles)
        {
            if (_lockFile is not null)
            {
                try
                {
                    _lockFile.Dispose();
                }
                catch (Exception ex)
                {
                    firstFailure = firstFailure is null ? ex : new AggregateException(firstFailure, ex);
                }
            }
            try
            {
                _databaseFile.Dispose();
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

    private bool DetectPeerChangeCore(
        out Page0CommitCounters currentCounters,
        out bool countersChanged,
        out bool extentGrew,
        out bool rawPage0Changed,
        out ulong diskExtentPages,
        out byte[]? diskPage0)
    {
        lock (_refreshGate)
        {
            currentCounters = _lastObservedCounters;
            diskExtentPages = _extentPages;
        }
        countersChanged = false;
        extentGrew = false;
        rawPage0Changed = false;
        diskPage0 = null;

        if (Volatile.Read(ref _disposed) != 0 || Exclusive)
        {
            return false;
        }

        ulong extentBytes = _databaseFile.GetExtent();
        ulong fileExtentPages = extentBytes / (ulong)Format.PageSize;
        if (fileExtentPages > diskExtentPages)
        {
            diskExtentPages = fileExtentPages;
            extentGrew = true;
        }

        byte[] page0 = new byte[Format.PageSize];
        TransferReceipt read0 = _databaseFile.ReadAt(0, page0);
        if (read0.Status == TransferStatus.Complete && read0.ProvenPrefixBytes >= (ulong)page0.Length)
        {
            diskPage0 = page0;
            currentCounters = Page0CommitCounters.Read(page0, Format);
            lock (_refreshGate)
            {
                countersChanged = currentCounters.DiffersFrom(_lastObservedCounters);
                rawPage0Changed = !_lastObservedPage0.AsSpan().SequenceEqual(page0);
            }
        }

        return countersChanged || extentGrew || rawPage0Changed;
    }

    private void NoteLocalDiskWrite(ulong offset, ReadOnlySpan<byte> written)
    {
        if (written.IsEmpty)
        {
            return;
        }
        ulong endBytes = checked(offset + (ulong)written.Length);
        ulong pageSize = (ulong)Format.PageSize;
        ulong endPages = (endBytes + pageSize - 1UL) / pageSize;

        lock (_refreshGate)
        {
            _localWriteGeneration++;
            if (endPages > _extentPages)
            {
                _extentPages = endPages;
            }
            if (offset < pageSize)
            {
                int start = (int)offset;
                int count = (int)Math.Min((ulong)written.Length, pageSize - offset);
                written[..count].CopyTo(_lastObservedPage0.AsSpan(start, count));
                _lastObservedCounters = Page0CommitCounters.Read(_lastObservedPage0, Format);
            }
        }
    }

    private void NoteLocalExtent(ulong extentBytes)
    {
        ulong pages = extentBytes / (ulong)Format.PageSize;
        lock (_refreshGate)
        {
            _localWriteGeneration++;
            if (pages > _extentPages)
            {
                _extentPages = pages;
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

    private NativeRangeRequest CreateLockFileRequest(ulong offset, ulong length, NativeLockMode mode) => new()
    {
        RequestId = Interlocked.Increment(ref _nextLockRequestId),
        Generation = 1,
        LogicalOwnerId = Locker,
        FileSessionIncarnation = _databaseFile.Incarnation,
        TargetHandleOwner = "session",
        ResourceNamespace = NativeResourceNamespace.LockFile,
        Offset = offset,
        Length = length,
        SharedOrExclusive = mode,
        WaitIntent = NativeWaitIntent.Immediate,
    };

    private void PopulateFallbackHolder(out string holderUser, out string holderMachine)
    {
        if (_lockFile is { } lf && lf.TryReadOtherActiveHolder(out string? u, out string? m) && u is not null && m is not null)
        {
            holderUser = u;
            holderMachine = m;
            return;
        }
        holderUser = "Admin";
        holderMachine = string.Empty;
    }

    private void PopulateTableHolder(ICompanionLockFile lf, ulong tableDefPage, out string holderUser, out string holderMachine)
    {
        if (lf.TryFindTableLockHolder(tableDefPage, out string? u, out string? m) && u is not null && m is not null)
        {
            holderUser = u;
            holderMachine = m;
            return;
        }
        PopulateFallbackHolder(out holderUser, out holderMachine);
    }

    private void RefreshProfileAndPolicyFromPage0Locked(byte[] diskPage0, ulong extentPages)
    {
        if (ProfileSelector.Select(diskPage0, out FileProfile? updatedProfile, Format) == ProfileRefusal.None
            && updatedProfile is not null)
        {
            Profile = updatedProfile;
            if (DatabaseHeader.TryDecode(diskPage0, Format, out DatabaseHeader? updatedHeader, out _) && updatedHeader is not null)
            {
                Header = updatedHeader;
            }
            bool prevHadProp = LargeFileAdmission.State == LargeFileState.LargeCapable
                || (LargeFileAdmission.State == LargeFileState.LargeActive && !LargeFileAdmission.MissingLargeModeProperty);
            LargeFileAdmission = LargeFileAdmissionPolicy.Evaluate(diskPage0, extentPages, prevHadProp, Format);
            if (updatedProfile.IsAce && (updatedProfile.IsLargeFileSealed || extentPages > LargeFileMode.StandardMaxPages))
            {
                _extentPolicy.CurrentMaxExtentBytes = LargeFileMode.LargeFileMaxExtentBytes;
            }
        }
    }

    private sealed class ExclusiveSessionSealOperations(
        NativeCompanionSession session,
        Func<IPositionedFile, bool> readHasLargeModeProperty) : ILargeFileSealOperations
    {
        private byte[]? _sealedPage0;
        private ulong _verifiedExtentPages;
        private bool _verifiedHasLargeProp;

        public bool TryQuiesce(out FileIdentity baselineIdentity, out string? failure)
        {
            baselineIdentity = session._databaseFile.Identity;
            if (Volatile.Read(ref session._disposed) != 0)
            {
                failure = "NativeCompanionSession is disposed.";
                return false;
            }
            if (session.ReadOnly)
            {
                failure = "Cannot seal a read-only NativeCompanionSession.";
                return false;
            }
            failure = null;
            return true;
        }

        public ExclusiveAcquireResult AcquireExclusive() =>
            session.Exclusive
                ? ExclusiveAcquireResult.Ok()
                : ExclusiveAcquireResult.PeerBusy("NativeCompanionSession is not open exclusively; exclusive OS admission is required to seal Page 0.");

        public bool TryVerifyExclusiveIdentityAndReadState(
            out FileIdentity exclusiveIdentity,
            out byte[] page0,
            out ulong extentPages,
            out bool hasLargeModeProperty,
            out string? failure)
        {
            exclusiveIdentity = session._databaseFile.Identity;
            page0 = new byte[session.Format.PageSize];
            extentPages = session._databaseFile.GetExtent() / (ulong)session.Format.PageSize;
            hasLargeModeProperty = false;
            TransferReceipt read = session._databaseFile.ReadAt(0, page0);
            if (read.Status != TransferStatus.Complete || read.ProvenPrefixBytes < (ulong)page0.Length)
            {
                failure = $"Failed to read Page 0 under exclusive seal admission (status={read.Status}).";
                return false;
            }
            hasLargeModeProperty = readHasLargeModeProperty(session._databaseFile);
            _verifiedExtentPages = extentPages;
            _verifiedHasLargeProp = hasLargeModeProperty;
            failure = null;
            return true;
        }

        public SealFlushResult WriteAndFlushSealedPage0(ReadOnlySpan<byte> sealedPage0)
        {
            byte[] copy = sealedPage0.ToArray();
            TransferReceipt written = session._databaseFile.WriteAt(0, copy);
            if (written.Status != TransferStatus.Complete || written.ProvenPrefixBytes < (ulong)copy.Length)
            {
                return written.ProvenPrefixBytes == 0
                    ? SealFlushResult.WriteFailed($"Page 0 seal write failed before bytes were written (status={written.Status}, err={written.NativeError}).")
                    : SealFlushResult.Uncertain($"Page 0 seal write partially completed ({written.ProvenPrefixBytes}/{copy.Length} bytes); on-disk state uncertain.");
            }
            FileOperationResult flushed = session._databaseFile.Flush();
            if (!flushed.Succeeded)
            {
                return SealFlushResult.Uncertain($"Page 0 seal Flush failed (err={flushed.NativeError}); on-disk durability uncertain.");
            }
            _sealedPage0 = copy;
            return SealFlushResult.Ok();
        }

        public bool TryReopenShared(out string? failure)
        {
            failure = null;
            return true;
        }

        public bool TryRebaseFreshBase(out string? failure)
        {
            byte[] page0 = _sealedPage0 ?? new byte[session.Format.PageSize];
            if (_sealedPage0 is null)
            {
                TransferReceipt read = session._databaseFile.ReadAt(0, page0);
                if (read.Status != TransferStatus.Complete || read.ProvenPrefixBytes < (ulong)page0.Length)
                {
                    failure = "Failed to reload sealed Page 0 during rebase.";
                    return false;
                }
            }
            session._extentPolicy.CurrentMaxExtentBytes = LargeFileMode.LargeFileMaxExtentBytes;
            session.Cache.NoteExtent(_verifiedExtentPages);
            // Gate 4 Finding #2: refresh all clean cached frames and check the receipt before advancing Page 0 baseline.
            ExternalInvalidationReceipt receipt = session.Cache.RefreshFromFile(pages: null);
            if (receipt.SessionClosed || receipt.SkippedActiveLoadPages.Count > 0)
            {
                failure = receipt.SessionClosed
                    ? "Page cache closed while rebasing fresh base after Page 0 seal."
                    : $"Page cache skipped {receipt.SkippedActiveLoadPages.Count} active-load page(s) while rebasing after Page 0 seal.";
                return false;
            }
            lock (session._refreshGate)
            {
                session._localWriteGeneration++;
                session._extentPages = Math.Max(session._extentPages, _verifiedExtentPages);
                session._lastObservedPage0 = page0;
                session._lastObservedCounters = Page0CommitCounters.Read(page0, session.Format);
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
            }
            failure = null;
            return true;
        }

        public void ReleaseExclusiveIfHeld()
        {
            // Exclusive NativeCompanionSession retains its pre-existing exclusive handle.
        }
    }

    private sealed class LocalWriteTrackingFile(NativeCompanionSession owner, IPositionedFile inner) : IPositionedFile
    {
        public ulong Incarnation => inner.Incarnation;

        public FileIdentity Identity => inner.Identity;

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default) =>
            inner.ReadAt(offset, buffer, cancellation);

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            TransferReceipt receipt = inner.WriteAt(offset, buffer, cancellation);
            if (receipt.ProvenPrefixBytes > 0)
            {
                int writtenBytes = (int)Math.Min((ulong)buffer.Length, receipt.ProvenPrefixBytes);
                owner.NoteLocalDiskWrite(offset, buffer.Span[..writtenBytes]);
            }
            return receipt;
        }

        public FileOperationResult Flush() => inner.Flush();

        public ulong GetExtent() => inner.GetExtent();

        public FileOperationResult SetExtent(ulong extent)
        {
            FileOperationResult result = inner.SetExtent(extent);
            if (result.Succeeded)
            {
                owner.NoteLocalExtent(extent);
            }
            return result;
        }

        public void Dispose()
        {
            // Borrowed handle owned by NativeCompanionSession.
        }
    }
}
