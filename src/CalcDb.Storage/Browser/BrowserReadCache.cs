namespace CalcDb.Storage.Browser;

/// <summary>Typed failure classification for browser-backed <see cref="IPageSource"/> loads (W-03/browser-read-cache, II-14 §§6–12).</summary>
public enum BrowserLoadFailureKind
{
    None,
    IncarnationMismatch,
    RangeRefused,
    BeyondExtent,
    SessionRevoked,
    SessionClosed,
    LeaseExpiredOrReleased,
    StaleFileSource,
    ShortRead,
    Cancelled,
    BrokerProtocolFailure,
    BrokerCohortAbandoned,
    BrokerLossReturnError,
    LinearMemoryViewInvalid,
    MemoryBudgetExhausted,
    BackendReadFailed,
}

/// <summary>Structured detail attached to <see cref="PageLoad.Detail"/> by <see cref="BrowserPageSource"/>.</summary>
public sealed record BrowserPageLoadDetail(
    BrowserLoadFailureKind FailureKind,
    BrowserRouteKind Route,
    BrowserAdmissionProfile AdmissionProfile,
    string? RefusalReason,
    PageReadResult? ReadResult = null,
    int? NativeCauseCode = null,
    SupervisorFailureRecord? SupervisorFailure = null);

/// <summary>
/// Immutable snapshot of page-boundary storage crossing metrics, cache hits, explicit mailbox copy bytes,
/// <c>FileReaderSync</c> ArrayBuffer fallback copies, broker queue occupancy, and peak memory watermarks (II-14 §12).
/// </summary>
public sealed record BrowserStorageCrossingSnapshot
{
    public long WarmCacheHits { get; init; }
    public long PageMisses { get; init; }
    public long SuccessfulLoads { get; init; }
    public long DirectReadCrossings { get; init; }
    public long BrokerReadCrossings { get; init; }
    public long BrokerExtentCrossings { get; init; }
    public long BrokerCrossings => BrokerReadCrossings + BrokerExtentCrossings;
    public long CooperatingReaderCrossings { get; init; }
    public long ExplicitMailboxBytesCopied { get; init; }
    public long FileReaderSyncArrayBufferCopies { get; init; }
    public long FileReaderSyncArrayBufferBytesCopied { get; init; }
    public long ShortReadCalls { get; init; }
    public long FailedCalls { get; init; }
    public long CancelledCalls { get; init; }
    public long UncertainOrBrokerLossCalls { get; init; }
    public long ProtocolRejectionCalls { get; init; }
    public int CurrentBrokerQueueOccupancy { get; init; }
    public int PeakBrokerQueueOccupancy { get; init; }
    public long ResidentImages { get; init; }
    public long ResidentImageBytes { get; init; }
    public long PeakLinearMemoryBytes { get; init; }
    public long PeakHostMemoryBytes { get; init; }
    public long PeakJointMemoryBytes { get; init; }
    public BrowserVerificationOrigin VerificationOrigin { get; init; } = BrowserVerificationOrigin.ConstructedModel;
    public bool IsObservedBrowserRuntime => VerificationOrigin == BrowserVerificationOrigin.ObservedBrowserRuntime;
}

/// <summary>
/// Thread-safe page-boundary storage crossing counters for browser read-cache workloads (II-14 §12, W-03/browser-read-cache).
/// Separates warm cache hits (0 broker crossings), page misses (<c>m</c>), explicit mailbox copy bytes (<c>~m * P</c> on broker
/// route vs <c>0</c> on direct route), <c>FileReaderSync</c> ArrayBuffer fallback copies, short/failed/uncertain calls,
/// and broker queue occupancy.
/// </summary>
public sealed class BrowserStorageCrossingCounters
{
    private long _pageMisses;
    private long _successfulLoads;
    private long _directReadCrossings;
    private long _brokerReadCrossings;
    private long _brokerExtentCrossings;
    private long _cooperatingReaderCrossings;
    private long _explicitMailboxBytesCopied;
    private long _fileReaderSyncArrayBufferCopies;
    private long _fileReaderSyncArrayBufferBytesCopied;
    private long _shortReadCalls;
    private long _failedCalls;
    private long _cancelledCalls;
    private long _uncertainOrBrokerLossCalls;
    private long _protocolRejectionCalls;
    private int _currentBrokerQueueOccupancy;
    private int _peakBrokerQueueOccupancy;

    public BrowserStorageCrossingCounters(BrowserVerificationOrigin verificationOrigin = BrowserVerificationOrigin.ConstructedModel)
    {
        VerificationOrigin = verificationOrigin;
    }

    public BrowserVerificationOrigin VerificationOrigin { get; }

    public bool IsObservedBrowserRuntime => VerificationOrigin == BrowserVerificationOrigin.ObservedBrowserRuntime;

    public long PageMisses => Volatile.Read(ref _pageMisses);
    public long SuccessfulLoads => Volatile.Read(ref _successfulLoads);
    public long DirectReadCrossings => Volatile.Read(ref _directReadCrossings);
    public long BrokerReadCrossings => Volatile.Read(ref _brokerReadCrossings);
    public long BrokerExtentCrossings => Volatile.Read(ref _brokerExtentCrossings);
    public long BrokerCrossings => BrokerReadCrossings + BrokerExtentCrossings;
    public long CooperatingReaderCrossings => Volatile.Read(ref _cooperatingReaderCrossings);
    public long ExplicitMailboxBytesCopied => Volatile.Read(ref _explicitMailboxBytesCopied);
    public long FileReaderSyncArrayBufferCopies => Volatile.Read(ref _fileReaderSyncArrayBufferCopies);
    public long FileReaderSyncArrayBufferBytesCopied => Volatile.Read(ref _fileReaderSyncArrayBufferBytesCopied);
    public long ShortReadCalls => Volatile.Read(ref _shortReadCalls);
    public long FailedCalls => Volatile.Read(ref _failedCalls);
    public long CancelledCalls => Volatile.Read(ref _cancelledCalls);
    public long UncertainOrBrokerLossCalls => Volatile.Read(ref _uncertainOrBrokerLossCalls);
    public long ProtocolRejectionCalls => Volatile.Read(ref _protocolRejectionCalls);
    public int CurrentBrokerQueueOccupancy => Volatile.Read(ref _currentBrokerQueueOccupancy);
    public int PeakBrokerQueueOccupancy => Volatile.Read(ref _peakBrokerQueueOccupancy);

    internal void RecordPageMiss() => Interlocked.Increment(ref _pageMisses);
    internal void RecordSuccessfulLoad() => Interlocked.Increment(ref _successfulLoads);
    internal void RecordDirectReadCrossings(int count) => Interlocked.Add(ref _directReadCrossings, count);
    internal void RecordBrokerExtentCrossing() => Interlocked.Increment(ref _brokerExtentCrossings);
    internal void RecordBrokerReadCrossings(int count, long explicitMailboxBytes)
    {
        if (count > 0)
        {
            Interlocked.Add(ref _brokerReadCrossings, count);
        }
        if (explicitMailboxBytes > 0)
        {
            Interlocked.Add(ref _explicitMailboxBytesCopied, explicitMailboxBytes);
        }
    }

    internal void RecordCooperatingReaderCrossings(int count, long arrayBufferBytes)
    {
        if (count > 0)
        {
            Interlocked.Add(ref _cooperatingReaderCrossings, count);
            Interlocked.Add(ref _fileReaderSyncArrayBufferCopies, count);
        }
        if (arrayBufferBytes > 0)
        {
            Interlocked.Add(ref _fileReaderSyncArrayBufferBytesCopied, arrayBufferBytes);
        }
    }

    internal void RecordShortRead() => Interlocked.Increment(ref _shortReadCalls);
    internal void RecordFailure() => Interlocked.Increment(ref _failedCalls);
    internal void RecordCancelled() => Interlocked.Increment(ref _cancelledCalls);
    internal void RecordUncertainOrBrokerLoss() => Interlocked.Increment(ref _uncertainOrBrokerLossCalls);
    internal void RecordProtocolRejection() => Interlocked.Increment(ref _protocolRejectionCalls);

    internal void EnterBrokerQueue()
    {
        int current = Interlocked.Increment(ref _currentBrokerQueueOccupancy);
        int seen;
        while (current > (seen = Volatile.Read(ref _peakBrokerQueueOccupancy)) &&
               Interlocked.CompareExchange(ref _peakBrokerQueueOccupancy, current, seen) != seen)
        {
        }
    }

    internal void ExitBrokerQueue() => Interlocked.Decrement(ref _currentBrokerQueueOccupancy);

    public BrowserStorageCrossingSnapshot Snapshot(CacheCounters? cacheCounters = null, BrowserMemorySnapshot? memory = null) => new()
    {
        WarmCacheHits = cacheCounters?.Hits ?? 0,
        PageMisses = PageMisses,
        SuccessfulLoads = SuccessfulLoads,
        DirectReadCrossings = DirectReadCrossings,
        BrokerReadCrossings = BrokerReadCrossings,
        BrokerExtentCrossings = BrokerExtentCrossings,
        CooperatingReaderCrossings = CooperatingReaderCrossings,
        ExplicitMailboxBytesCopied = ExplicitMailboxBytesCopied,
        FileReaderSyncArrayBufferCopies = FileReaderSyncArrayBufferCopies,
        FileReaderSyncArrayBufferBytesCopied = FileReaderSyncArrayBufferBytesCopied,
        ShortReadCalls = ShortReadCalls,
        FailedCalls = FailedCalls,
        CancelledCalls = CancelledCalls,
        UncertainOrBrokerLossCalls = UncertainOrBrokerLossCalls,
        ProtocolRejectionCalls = ProtocolRejectionCalls,
        CurrentBrokerQueueOccupancy = CurrentBrokerQueueOccupancy,
        PeakBrokerQueueOccupancy = PeakBrokerQueueOccupancy,
        ResidentImages = cacheCounters?.ResidentImages ?? 0,
        ResidentImageBytes = cacheCounters?.ResidentImageBytes ?? 0,
        PeakLinearMemoryBytes = memory?.PeakLinearBytes ?? 0,
        PeakHostMemoryBytes = memory?.PeakHostBytes ?? 0,
        PeakJointMemoryBytes = memory?.PeakJointBytes ?? 0,
        VerificationOrigin = VerificationOrigin,
    };
}

/// <summary>
/// <see cref="IBrowserSyncHandleBackend"/> adapter for the <see cref="BrowserAdmissionProfile.CooperatingReaderFallback"/>
/// route over a <see cref="CooperatingLockGrant"/> and <see cref="RetainedReaderSource"/> (II-14 §§9, 12; T-PLAT-18, T-PLAT-19).
/// Explicitly models the extra <c>FileReaderSync</c> ArrayBuffer allocation + copy and refuses reloads after grant release
/// or entry removal/recreation (<c>NotReadableError</c>).
/// </summary>
public sealed class CooperatingReaderHandleBackend : IBrowserSyncHandleBackend
{
    private readonly CooperatingLockGrant _grant;
    private readonly RetainedReaderSource _source;
    private readonly Func<ulong> _extentProvider;
    private readonly Func<ulong>? _liveIncarnationProvider;
    private int _closed;
    private int _incarnationStale;
    private long _arrayBufferAllocationCount;
    private long _arrayBufferBytesCopied;

    public CooperatingReaderHandleBackend(
        string backendHandleId,
        CooperatingLockGrant grant,
        RetainedReaderSource source,
        Func<ulong> extentProvider,
        Func<ulong>? liveIncarnationProvider = null)
    {
        if (string.IsNullOrWhiteSpace(backendHandleId))
        {
            throw new ArgumentException("BackendHandleId is required.", nameof(backendHandleId));
        }
        ArgumentNullException.ThrowIfNull(grant);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(extentProvider);

        BackendHandleId = backendHandleId;
        _grant = grant;
        _source = source;
        _extentProvider = extentProvider;
        _liveIncarnationProvider = liveIncarnationProvider;
    }

    public string BackendHandleId { get; }

    public BrowserVerificationOrigin VerificationOrigin => BrowserVerificationOrigin.ConstructedModel;

    public string ModeRequested => "read-only";

    /// <summary>Explicitly distinct from native <c>FileSystemSyncAccessHandle</c> read-only mode (II-14 §9).</summary>
    public string ModeEffective => "cooperating-file-reader-sync";

    public bool IsClosed => Volatile.Read(ref _closed) != 0 || !_grant.IsHeld || !_source.IsLive;

    public long ArrayBufferAllocationCount => Volatile.Read(ref _arrayBufferAllocationCount);

    public long ArrayBufferBytesCopied => Volatile.Read(ref _arrayBufferBytesCopied);

    public BrowserPrimitiveResult Read(ulong offset, Span<byte> destination)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return BrowserPrimitiveResult.Failure(
                BrowserReceiptTranslator.CauseSessionRevoked,
                "InvalidStateError",
                "Cooperating reader handle is closed.");
        }
        if (!_grant.IsHeld)
        {
            return BrowserPrimitiveResult.Failure(
                BrowserReceiptTranslator.CauseSessionRevoked,
                "InvalidStateError",
                "Cooperating reader reload refused after Web Lock grant release (II-14 §9).");
        }
        if (IsIncarnationStale())
        {
            return BrowserPrimitiveResult.Failure(
                BrowserReceiptTranslator.CauseNotReadable,
                "NotReadableError",
                $"Stale File source for '{_source.CanonicalEntryKey}': entry incarnation changed; cannot reopen or mix pages (II-14 §9, T-PLAT-19).");
        }

        // Model FileReaderSync.readAsArrayBuffer: allocates a separate host ArrayBuffer temporary,
        // reads the bounded slice into it, then copies proven bytes into destination (II-14 §§9, 12).
        byte[] arrayBuffer = destination.Length > 0 ? new byte[destination.Length] : [];
        BrowserPrimitiveResult raw = _source.ReadSlice(offset, arrayBuffer);
        if (!raw.Succeeded || raw.ThrewException)
        {
            if (raw.NativeCauseCode == BrowserReceiptTranslator.CauseNotReadable)
            {
                Interlocked.Exchange(ref _incarnationStale, 1);
            }
            return raw;
        }

        ulong reported = raw.RawByteCount ?? 0;
        if (reported > (ulong)destination.Length)
        {
            return BrowserPrimitiveResult.Failure(
                BrowserReceiptTranslator.CauseAdapterViolation,
                "RangeError",
                $"Cooperating reader slice reported {reported} bytes for a {destination.Length}-byte request.");
        }

        int copyLen = (int)reported;
        if (copyLen > 0)
        {
            arrayBuffer.AsSpan(0, copyLen).CopyTo(destination[..copyLen]);
        }

        Interlocked.Increment(ref _arrayBufferAllocationCount);
        Interlocked.Add(ref _arrayBufferBytesCopied, copyLen);
        return raw;
    }

    public BrowserPrimitiveResult Write(ulong offset, ReadOnlySpan<byte> source) =>
        BrowserPrimitiveResult.Failure(
            BrowserReceiptTranslator.CausePermissionDenied,
            "NoModificationAllowedError",
            "Write is prohibited on a CooperatingReaderFallback handle.");

    public BrowserPrimitiveResult Flush() =>
        BrowserPrimitiveResult.Failure(
            BrowserReceiptTranslator.CausePermissionDenied,
            "NoModificationAllowedError",
            "Flush is prohibited on a read-only CooperatingReaderFallback handle.");

    public BrowserPrimitiveResult GetSize()
    {
        if (Volatile.Read(ref _closed) != 0 || !_grant.IsHeld)
        {
            return BrowserPrimitiveResult.Failure(
                BrowserReceiptTranslator.CauseSessionRevoked,
                "InvalidStateError",
                "Cooperating reader handle is closed or its Web Lock grant was released.");
        }
        if (IsIncarnationStale())
        {
            return BrowserPrimitiveResult.Failure(
                BrowserReceiptTranslator.CauseNotReadable,
                "NotReadableError",
                $"Stale File source for '{_source.CanonicalEntryKey}': entry incarnation changed; cannot reopen or mix pages (II-14 §9, T-PLAT-19).");
        }
        if (!_source.IsLive)
        {
            return BrowserPrimitiveResult.Failure(
                BrowserReceiptTranslator.CauseSessionRevoked,
                "InvalidStateError",
                "Cooperating reader source was invalidated.");
        }
        return BrowserPrimitiveResult.OkOperation(_extentProvider());
    }

    private bool IsIncarnationStale()
    {
        if (Volatile.Read(ref _incarnationStale) != 0)
        {
            return true;
        }
        if (_liveIncarnationProvider is not null)
        {
            ulong liveInc = _liveIncarnationProvider();
            if (liveInc != _source.CapturedIncarnation)
            {
                Interlocked.Exchange(ref _incarnationStale, 1);
                _source.Invalidate($"Entry '{_source.CanonicalEntryKey}' incarnation changed ({_source.CapturedIncarnation} -> {liveInc}); stale File snapshot cannot reopen or mix pages (II-14 §9, T-PLAT-19).");
                return true;
            }
        }
        if (!_source.IsLive && _source.InvalidationReason is { } reason && reason.Contains("incarnation changed", StringComparison.Ordinal))
        {
            Interlocked.Exchange(ref _incarnationStale, 1);
            return true;
        }
        return false;
    }

    public BrowserPrimitiveResult Truncate(ulong newSize) =>
        BrowserPrimitiveResult.Failure(
            BrowserReceiptTranslator.CausePermissionDenied,
            "NoModificationAllowedError",
            "Truncate is prohibited on a CooperatingReaderFallback handle.");

    public BrowserPrimitiveResult Close()
    {
        Interlocked.Exchange(ref _closed, 1);
        return BrowserPrimitiveResult.OkOperation();
    }

    public void Dispose() => Close();
}

/// <summary>
/// Browser-aware <see cref="IPageSource"/> delegating positioned page reads to <see cref="FilePageSource"/> over
/// <see cref="BrowserPositionedFile"/> (W-03/browser-read-cache, II-14 §§6–12, II-16 §§16, 23).
/// Supports direct prepared handles, broker mailbox routes (with caller-side single-slot queue serialization and
/// occupancy tracking), and cooperating-reader fallback routes; never publishes partial, stale, or revoked frames.
/// </summary>
public sealed class BrowserPageSource : IPageSource, IDisposable
{
    private readonly BrowserPositionedFile _file;
    private readonly FilePageSource _inner;
    private readonly uint _pageSize;
    private readonly ulong _maximumPageNumber;
    private readonly ulong _maximumFileExtent;
    private readonly BrowserMemoryBudget? _memoryBudget;
    private readonly VersionedLinearMemoryBuffer? _linearMemory;
    private volatile BrowserMailbox? _brokerMailbox;
    private volatile BrowserLifecycleSupervisor? _supervisor;
    private SemaphoreSlim? _brokerSlotGate;
    private bool _ownsBrokerSlotGate;
    private readonly Lock _gateLifecycleLock = new();
    private int _activeGateUsers;
    private bool _gateDisposed;
    private BrowserPageLoadDetail? _lastFailureDetail;
    private int _disposed;

    public BrowserPageSource(
        BrowserPositionedFile file,
        uint pageSize,
        ulong maximumPageNumber,
        ulong maximumFileExtent,
        BrowserStorageCrossingCounters? counters = null,
        BrowserMemoryBudget? memoryBudget = null,
        VersionedLinearMemoryBuffer? linearMemory = null,
        BrowserMailbox? brokerMailbox = null,
        BrowserLifecycleSupervisor? supervisor = null,
        SemaphoreSlim? sharedBrokerSlotGate = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 512u);

        _file = file;
        _pageSize = pageSize;
        _maximumPageNumber = maximumPageNumber;
        _maximumFileExtent = maximumFileExtent;
        _inner = new FilePageSource(file, pageSize, maximumPageNumber, maximumFileExtent);
        Counters = counters ?? new BrowserStorageCrossingCounters(file.VerificationOrigin);
        _memoryBudget = memoryBudget;
        _linearMemory = linearMemory;
        _brokerMailbox = brokerMailbox;
        _supervisor = supervisor;

        if (file.Session.Route == BrowserRouteKind.BrokerOwnedHandle)
        {
            if (sharedBrokerSlotGate is not null)
            {
                _brokerSlotGate = sharedBrokerSlotGate;
                _ownsBrokerSlotGate = false;
            }
            else
            {
                _brokerSlotGate = new SemaphoreSlim(1, 1);
                _ownsBrokerSlotGate = true;
            }
        }
    }

    /// <summary>
    /// Update broker mailbox, supervisor, and optional shared single-slot gate after quiescent route migration
    /// (<c>DirectPreparedHandle &lt;-&gt; BrokerOwnedHandle</c>, <c>II-14 §5</c>).
    /// </summary>
    public void UpdateBrokerContext(
        BrowserMailbox? brokerMailbox,
        BrowserLifecycleSupervisor? supervisor,
        SemaphoreSlim? sharedBrokerSlotGate = null)
    {
        SemaphoreSlim? oldOwnedGate = null;
        lock (_gateLifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            if (_activeGateUsers > 0)
            {
                throw new InvalidOperationException("Cannot update broker context while broker page-load requests remain active (migration must be quiescent; II-14 §5).");
            }

            if (_ownsBrokerSlotGate && _brokerSlotGate is not null && !ReferenceEquals(_brokerSlotGate, sharedBrokerSlotGate))
            {
                oldOwnedGate = _brokerSlotGate;
            }

            _brokerMailbox = brokerMailbox;
            _supervisor = supervisor;

            if (_file.Session.Route == BrowserRouteKind.BrokerOwnedHandle)
            {
                if (sharedBrokerSlotGate is not null)
                {
                    _brokerSlotGate = sharedBrokerSlotGate;
                    _ownsBrokerSlotGate = false;
                }
                else
                {
                    _brokerSlotGate = new SemaphoreSlim(1, 1);
                    _ownsBrokerSlotGate = true;
                }
            }
            else
            {
                _brokerSlotGate = null;
                _ownsBrokerSlotGate = false;
            }
        }

        oldOwnedGate?.Dispose();
    }

    public BrowserPositionedFile File => _file;

    public FileIdentity Identity => _file.Identity;

    public BrowserStorageCrossingCounters Counters { get; }

    public BrowserVerificationOrigin VerificationOrigin => _file.VerificationOrigin;

    public bool IsObservedBrowserRuntime => _file.IsObservedBrowserRuntime;

    /// <summary>Most recent typed failure detail observed by <see cref="Load"/>, for diagnostics and verification.</summary>
    public BrowserPageLoadDetail? LastFailureDetail => Volatile.Read(ref _lastFailureDetail);

    public bool TryGetExtentPages(out ulong pageCount)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            pageCount = 0;
            return false;
        }
        return _inner.TryGetExtentPages(out pageCount);
    }

    public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
    {
        Counters.RecordPageMiss();
        BrowserRouteKind route = _file.Session.Route;
        BrowserAdmissionProfile profile = _file.Session.AdmissionProfile;

        if (image.Page.FileIncarnation != _file.Incarnation)
        {
            return RecordFailure(
                BrowserLoadFailureKind.IncarnationMismatch,
                "BrowserRead.IncarnationMismatch",
                $"Image of file incarnation {image.Page.FileIncarnation}, not {_file.Incarnation}.",
                route,
                profile);
        }

        BrowserRangeValidation rangeCheck = BrowserFileOffsetValidation.ValidatePageRange(
            image.Page.PageNumber,
            _pageSize,
            _maximumPageNumber,
            _maximumFileExtent);
        if (!rangeCheck.IsValid)
        {
            return RecordFailure(
                BrowserLoadFailureKind.RangeRefused,
                rangeCheck.RefusalReason,
                rangeCheck.Detail,
                route,
                profile,
                nativeCauseCode: BrowserReceiptTranslator.CauseRangeOverflow);
        }

        if (TryCheckPreIoSessionState(route, profile, out PageLoad? preRefusal))
        {
            return preRefusal!;
        }

        // Charge transient host ArrayBuffer temporary for FileReaderSync cooperating-reader fallback (II-14 §§9, 10, 12).
        BrowserMemoryReservation? fallbackTempReservation = null;
        if (_memoryBudget is not null && profile == BrowserAdmissionProfile.CooperatingReaderFallback)
        {
            BrowserMemoryReservationResult tempRes = _memoryBudget.TryReserveHost(
                BrowserHostMemoryCategory.BrowserApiTemporaries,
                _pageSize,
                $"FileReaderSync.Page{image.Page.PageNumber}");
            if (!tempRes.Admitted)
            {
                return RecordFailure(
                    BrowserLoadFailureKind.MemoryBudgetExhausted,
                    tempRes.RefusalReason,
                    tempRes.Detail,
                    route,
                    profile);
            }
            fallbackTempReservation = tempRes.Reservation;
        }

        bool acquiredGateUserRef = false;
        bool enteredBrokerQueue = false;
        bool enteredBrokerGate = false;
        SemaphoreSlim? activeBrokerGate = null;
        try
        {
            lock (_gateLifecycleLock)
            {
                if (_brokerSlotGate is not null)
                {
                    if (_gateDisposed || Volatile.Read(ref _disposed) != 0)
                    {
                        return RecordFailure(
                            BrowserLoadFailureKind.SessionClosed,
                            "BrowserRead.SessionClosed",
                            "Browser page source is disposed; cannot enter broker mailbox queue.",
                            route,
                            profile,
                            nativeCauseCode: BrowserReceiptTranslator.CauseSessionRevoked);
                    }
                    activeBrokerGate = _brokerSlotGate;
                    _activeGateUsers++;
                    acquiredGateUserRef = true;
                }
            }

            if (activeBrokerGate is not null)
            {
                Counters.EnterBrokerQueue();
                enteredBrokerQueue = true;
                try
                {
                    activeBrokerGate.Wait(unwanted);
                    enteredBrokerGate = true;
                }
                catch (OperationCanceledException)
                {
                    Counters.RecordCancelled();
                    BrowserPageLoadDetail cancelDetail = new(
                        BrowserLoadFailureKind.Cancelled,
                        route,
                        profile,
                        "BrowserRead.CancelledWhileQueued");
                    Volatile.Write(ref _lastFailureDetail, cancelDetail);
                    return new PageLoad(false, $"Page {image.Page.PageNumber}: Cancelled while waiting for broker mailbox slot.", cancelDetail);
                }
            }

            // Re-check supervisor failure (EndSession/ReturnError priority), revocation, closure, lease, and view guard after waking (II-14 §§8, 10).
            if (TryCheckPreIoSessionState(route, profile, out PageLoad? postQueueRefusal))
            {
                return postQueueRefusal!;
            }

            PageLoad innerLoad;
            try
            {
                innerLoad = _inner.Load(image, frame, unwanted);
            }
            catch (BrowserCohortAbandonedException ex)
            {
                if (route == BrowserRouteKind.BrokerOwnedHandle)
                {
                    Counters.RecordBrokerExtentCrossing();
                    if (ex.Attempt?.Operation == BrowserMailboxOp.Read)
                    {
                        Counters.RecordBrokerReadCrossings(1, 0);
                    }
                }
                Counters.RecordUncertainOrBrokerLoss();
                if (_brokerMailbox?.LoadFailureRequest() == BrowserFailureRequestReason.Protocol)
                {
                    Counters.RecordProtocolRejection();
                }
                RecordFailureDetailOnly(
                    BrowserLoadFailureKind.BrokerCohortAbandoned,
                    "BrowserRead.BrokerCohortAbandoned",
                    route,
                    profile,
                    nativeCauseCode: BrowserReceiptTranslator.CauseSessionRevoked,
                    supervisorFailure: ex.FailureRecord ?? _supervisor?.FailureRecord);
                throw;
            }
            catch (IOException ex)
            {
                if (route == BrowserRouteKind.BrokerOwnedHandle &&
                    !ex.Message.StartsWith("Cannot query extent on closed/revoked", StringComparison.Ordinal))
                {
                    Counters.RecordBrokerExtentCrossing();
                }
                return ClassifyIoException(ex, route, profile);
            }

            PageReadResult? read = innerLoad.Detail as PageReadResult;
            RecordCrossingsForCompletedCall(route, profile, read);

            if (innerLoad.Succeeded)
            {
                Counters.RecordSuccessfulLoad();
                BrowserPageLoadDetail okDetail = new(BrowserLoadFailureKind.None, route, profile, null, read);
                return new PageLoad(true, null, okDetail);
            }

            return ClassifyFailedLoad(image, innerLoad, read, route, profile);
        }
        finally
        {
            try
            {
                if (enteredBrokerGate)
                {
                    activeBrokerGate!.Release();
                }
            }
            finally
            {
                if (enteredBrokerQueue)
                {
                    Counters.ExitBrokerQueue();
                }
                if (acquiredGateUserRef)
                {
                    SemaphoreSlim? toDispose = null;
                    lock (_gateLifecycleLock)
                    {
                        _activeGateUsers--;
                        if (Volatile.Read(ref _disposed) != 0 && _activeGateUsers == 0 && !_gateDisposed)
                        {
                            _gateDisposed = true;
                            if (_ownsBrokerSlotGate)
                            {
                                toDispose = _brokerSlotGate;
                            }
                        }
                    }
                    toDispose?.Dispose();
                }
                fallbackTempReservation?.Dispose();
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            SemaphoreSlim? toDispose = null;
            lock (_gateLifecycleLock)
            {
                if (_activeGateUsers == 0 && !_gateDisposed)
                {
                    _gateDisposed = true;
                    if (_ownsBrokerSlotGate)
                    {
                        toDispose = _brokerSlotGate;
                    }
                }
            }
            toDispose?.Dispose();
        }
    }

    private bool TryCheckPreIoSessionState(BrowserRouteKind route, BrowserAdmissionProfile profile, out PageLoad? refusal)
    {
        if (_supervisor is { IsSessionFailed: true })
        {
            Counters.RecordUncertainOrBrokerLoss();
            SupervisorFailureRecord? supFailure = _supervisor.FailureRecord;
            bool isProtocol = _brokerMailbox?.LoadFailureRequest() == BrowserFailureRequestReason.Protocol;
            if (isProtocol)
            {
                Counters.RecordProtocolRejection();
            }

            if (supFailure is null || supFailure.SelectedExit == BrowserFailureExitKind.EndSession)
            {
                RecordFailureDetailOnly(
                    BrowserLoadFailureKind.BrokerCohortAbandoned,
                    "BrowserRead.BrokerCohortAbandoned",
                    route,
                    profile,
                    nativeCauseCode: BrowserReceiptTranslator.CauseSessionRevoked,
                    supervisorFailure: supFailure);
                throw new BrowserCohortAbandonedException(
                    supFailure,
                    null,
                    supFailure?.Detail ?? "Browser storage cohort ended via EndSession; no frame may publish (II-14 §8, T-PLAT-13).");
            }

            refusal = RecordFailure(
                isProtocol ? BrowserLoadFailureKind.BrokerProtocolFailure : BrowserLoadFailureKind.BrokerLossReturnError,
                isProtocol ? "BrowserRead.BrokerProtocolFailure" : "BrowserRead.BrokerLossReturnError",
                supFailure.Detail,
                route,
                profile,
                nativeCauseCode: BrowserReceiptTranslator.CauseSessionRevoked,
                supervisorFailure: supFailure);
            return true;
        }

        if (_file.Session.IsRevoked)
        {
            refusal = RecordFailure(
                BrowserLoadFailureKind.SessionRevoked,
                "BrowserRead.SessionRevoked",
                $"Browser session revoked ({_file.Session.RevocationReason ?? "SessionRevoked"}); no frame published.",
                route,
                profile,
                nativeCauseCode: BrowserReceiptTranslator.CauseSessionRevoked);
            return true;
        }

        if (_file.Session.IsClosed || _file.Session.IsClosing || Volatile.Read(ref _disposed) != 0)
        {
            refusal = RecordFailure(
                BrowserLoadFailureKind.SessionClosed,
                "BrowserRead.SessionClosed",
                "Browser session is closing or closed; no frame published.",
                route,
                profile,
                nativeCauseCode: BrowserReceiptTranslator.CauseSessionRevoked);
            return true;
        }

        if (_file.Session.Lease is { IsHeld: false })
        {
            refusal = RecordFailure(
                BrowserLoadFailureKind.LeaseExpiredOrReleased,
                "BrowserRead.LeaseExpiredOrReleased",
                "Browser session lease was released or expired; reload refused (II-14 §9).",
                route,
                profile,
                nativeCauseCode: BrowserReceiptTranslator.CauseSessionRevoked);
            return true;
        }

        // On broker route, enforce II-14 §10 rule: no live JavaScript typed-array view may be held across a broker wait.
        if (route == BrowserRouteKind.BrokerOwnedHandle && _linearMemory is not null && !_linearMemory.CanCrossAsyncBoundary(out string? viewRefusal))
        {
            refusal = RecordFailure(
                BrowserLoadFailureKind.LinearMemoryViewInvalid,
                viewRefusal,
                "Cannot enter broker read while a live LinearMemoryViewGuard view is held (II-14 §10, T-PLAT-15).",
                route,
                profile);
            return true;
        }

        refusal = null;
        return false;
    }

    private void RecordCrossingsForCompletedCall(BrowserRouteKind route, BrowserAdmissionProfile profile, PageReadResult? read)
    {
        if (route == BrowserRouteKind.BrokerOwnedHandle)
        {
            Counters.RecordBrokerExtentCrossing();
            if (read is not null)
            {
                int brokerReadTrips = read.Transfers;
                if (_brokerMailbox is not null && read.BytesReceived > 0)
                {
                    ulong arenaCap = (ulong)_brokerMailbox.ArenaCapacity;
                    int chunksForBytes = checked((int)((read.BytesReceived + arenaCap - 1UL) / arenaCap));
                    if (chunksForBytes > brokerReadTrips)
                    {
                        brokerReadTrips = chunksForBytes;
                    }
                }
                Counters.RecordBrokerReadCrossings(brokerReadTrips, checked((long)read.BytesReceived));
            }
        }
        else if (read is not null)
        {
            if (profile == BrowserAdmissionProfile.CooperatingReaderFallback)
            {
                int arrayBufferCopies = read.BytesReceived > 0 || read.Outcome == PageReadOutcome.FullPage ? read.Transfers : 0;
                Counters.RecordCooperatingReaderCrossings(arrayBufferCopies, checked((long)read.BytesReceived));
            }
            else
            {
                Counters.RecordDirectReadCrossings(read.Transfers);
            }
        }
    }

    private PageLoad ClassifyIoException(IOException ex, BrowserRouteKind route, BrowserAdmissionProfile profile)
    {
        if (_brokerMailbox?.LoadFailureRequest() == BrowserFailureRequestReason.Protocol)
        {
            Counters.RecordProtocolRejection();
            Counters.RecordUncertainOrBrokerLoss();
            return RecordFailure(
                BrowserLoadFailureKind.BrokerProtocolFailure,
                "BrowserRead.BrokerProtocolFailure",
                ex.Message,
                route,
                profile,
                nativeCauseCode: BrowserReceiptTranslator.CauseSessionRevoked,
                supervisorFailure: _supervisor?.FailureRecord);
        }
        if (_supervisor is { IsSessionFailed: true })
        {
            Counters.RecordUncertainOrBrokerLoss();
            return RecordFailure(
                BrowserLoadFailureKind.BrokerLossReturnError,
                "BrowserRead.BrokerLossReturnError",
                ex.Message,
                route,
                profile,
                nativeCauseCode: BrowserReceiptTranslator.CauseSessionRevoked,
                supervisorFailure: _supervisor.FailureRecord);
        }
        if (ex.Message.Contains("NotReadableError", StringComparison.Ordinal) ||
            ex.Message.Contains("Stale File source", StringComparison.Ordinal))
        {
            return RecordFailure(
                BrowserLoadFailureKind.StaleFileSource,
                "BrowserRead.StaleFileSource",
                ex.Message,
                route,
                profile,
                nativeCauseCode: BrowserReceiptTranslator.CauseNotReadable);
        }
        if (_file.Session.IsRevoked)
        {
            return RecordFailure(
                BrowserLoadFailureKind.SessionRevoked,
                "BrowserRead.SessionRevoked",
                ex.Message,
                route,
                profile,
                nativeCauseCode: BrowserReceiptTranslator.CauseSessionRevoked);
        }
        if (_file.Session.IsClosed || _file.Session.IsClosing)
        {
            return RecordFailure(
                BrowserLoadFailureKind.SessionClosed,
                "BrowserRead.SessionClosed",
                ex.Message,
                route,
                profile,
                nativeCauseCode: BrowserReceiptTranslator.CauseSessionRevoked);
        }
        if (_file.Session.Lease is { IsHeld: false })
        {
            return RecordFailure(
                BrowserLoadFailureKind.LeaseExpiredOrReleased,
                "BrowserRead.LeaseExpiredOrReleased",
                ex.Message,
                route,
                profile,
                nativeCauseCode: BrowserReceiptTranslator.CauseSessionRevoked);
        }

        return RecordFailure(
            BrowserLoadFailureKind.BackendReadFailed,
            "BrowserRead.GetExtentFailed",
            ex.Message,
            route,
            profile,
            nativeCauseCode: BrowserReceiptTranslator.CauseBackendException);
    }

    private PageLoad ClassifyFailedLoad(
        ImageId image,
        PageLoad innerLoad,
        PageReadResult? read,
        BrowserRouteKind route,
        BrowserAdmissionProfile profile)
    {
        if (read is null)
        {
            string msg = innerLoad.Failure ?? $"Page {image.Page.PageNumber} load failed.";
            BrowserLoadFailureKind kind = msg.Contains("beyond the file extent", StringComparison.Ordinal)
                ? BrowserLoadFailureKind.BeyondExtent
                : BrowserLoadFailureKind.BackendReadFailed;
            return RecordFailure(kind, $"BrowserRead.{kind}", msg, route, profile);
        }

        if (read.Outcome == PageReadOutcome.Cancelled)
        {
            Counters.RecordCancelled();
            BrowserPageLoadDetail cancelDetail = new(
                BrowserLoadFailureKind.Cancelled,
                route,
                profile,
                "BrowserRead.Cancelled",
                read,
                read.LastReceipt?.NativeError);
            Volatile.Write(ref _lastFailureDetail, cancelDetail);
            return new PageLoad(false, innerLoad.Failure, cancelDetail);
        }

        if (read.Outcome == PageReadOutcome.Truncated)
        {
            Counters.RecordShortRead();
            return RecordFailure(
                BrowserLoadFailureKind.ShortRead,
                "BrowserRead.ShortRead",
                innerLoad.Failure ?? $"Page {image.Page.PageNumber}: truncated after {read.BytesReceived} bytes.",
                route,
                profile,
                read,
                read.LastReceipt?.NativeError);
        }

        int? nativeError = read.LastReceipt?.NativeError;
        if (nativeError == BrowserReceiptTranslator.CauseNotReadable)
        {
            return RecordFailure(
                BrowserLoadFailureKind.StaleFileSource,
                "BrowserRead.StaleFileSource",
                innerLoad.Failure ?? "Stale cooperating reader File source (NotReadableError).",
                route,
                profile,
                read,
                nativeError);
        }

        if (_brokerMailbox?.LoadFailureRequest() == BrowserFailureRequestReason.Protocol)
        {
            Counters.RecordProtocolRejection();
            Counters.RecordUncertainOrBrokerLoss();
            return RecordFailure(
                BrowserLoadFailureKind.BrokerProtocolFailure,
                "BrowserRead.BrokerProtocolFailure",
                innerLoad.Failure ?? "Broker mailbox Protocol failure prevented frame publication.",
                route,
                profile,
                read,
                nativeError,
                _supervisor?.FailureRecord);
        }

        if (_supervisor is { IsSessionFailed: true })
        {
            Counters.RecordUncertainOrBrokerLoss();
            return RecordFailure(
                BrowserLoadFailureKind.BrokerLossReturnError,
                "BrowserRead.BrokerLossReturnError",
                innerLoad.Failure ?? _supervisor.FailureRecord?.Detail ?? "Broker cohort failed (ReturnError exit).",
                route,
                profile,
                read,
                nativeError,
                _supervisor.FailureRecord);
        }

        if (nativeError == BrowserReceiptTranslator.CauseSessionRevoked)
        {
            BrowserLoadFailureKind kind = _file.Session.Lease is { IsHeld: false }
                ? BrowserLoadFailureKind.LeaseExpiredOrReleased
                : (_file.Session.IsClosed || _file.Session.IsClosing
                    ? BrowserLoadFailureKind.SessionClosed
                    : BrowserLoadFailureKind.SessionRevoked);
            return RecordFailure(kind, $"BrowserRead.{kind}", innerLoad.Failure ?? $"Browser session unavailable ({kind}).", route, profile, read, nativeError);
        }

        return RecordFailure(
            BrowserLoadFailureKind.BackendReadFailed,
            "BrowserRead.BackendReadFailed",
            innerLoad.Failure ?? $"Page {image.Page.PageNumber} load failed ({read.Outcome}).",
            route,
            profile,
            read,
            nativeError);
    }

    private PageLoad RecordFailure(
        BrowserLoadFailureKind kind,
        string? refusalReason,
        string message,
        BrowserRouteKind route,
        BrowserAdmissionProfile profile,
        PageReadResult? read = null,
        int? nativeCauseCode = null,
        SupervisorFailureRecord? supervisorFailure = null)
    {
        BrowserPageLoadDetail detail = RecordFailureDetailOnly(kind, refusalReason, route, profile, read, nativeCauseCode, supervisorFailure);
        return new PageLoad(false, message, detail);
    }

    private BrowserPageLoadDetail RecordFailureDetailOnly(
        BrowserLoadFailureKind kind,
        string? refusalReason,
        BrowserRouteKind route,
        BrowserAdmissionProfile profile,
        PageReadResult? read = null,
        int? nativeCauseCode = null,
        SupervisorFailureRecord? supervisorFailure = null)
    {
        Counters.RecordFailure();
        BrowserPageLoadDetail detail = new(kind, route, profile, refusalReason, read, nativeCauseCode, supervisorFailure);
        Volatile.Write(ref _lastFailureDetail, detail);
        return detail;
    }
}

/// <summary>Outcome of constructing a budget-checked <see cref="BrowserReadCacheSession"/>.</summary>
public sealed record BrowserReadCacheCreationResult(
    bool Succeeded,
    BrowserReadCacheSession? Session,
    string? RefusalReason,
    string Detail);

/// <summary>
/// W-03/browser-read-cache binding: instantiates the shared <see cref="PageCache"/> (<c>W-03/cache-algorithms</c>)
/// over <see cref="BrowserPositionedFile"/> (<c>W-03/browser-storage</c>) via <see cref="BrowserPageSource"/>,
/// with <see cref="IPageCodec"/> decoding, <see cref="ReadView"/> / <c>VIEW-ADMIT</c> registration,
/// <see cref="BrowserMemoryBudget"/> accounting, <see cref="VersionedLinearMemoryBuffer"/> guards, and
/// <see cref="BrowserStorageCrossingCounters"/> metrics (II-14 §§10–12, II-16 §§16, 23).
/// </summary>
public sealed class BrowserReadCacheSession : IDisposable
{
    private readonly bool _ownsFile;
    private readonly BrowserMemoryReservation? _initialBudgetReservation;
    private int _disposed;

    public BrowserReadCacheSession(
        BrowserPositionedFile file,
        int pageSize,
        int frameCount,
        ulong maximumPageNumber = 0xFF_FFFFUL,
        ulong maximumFileExtent = BrowserReceiptTranslator.DefaultFormatExtentLimit,
        int? scanAllowance = null,
        int maxWaitersPerLoad = 64,
        ISpillStore? spill = null,
        IPageCodec? codec = null,
        LocalLockManager? locks = null,
        BrowserMemoryBudget? memoryBudget = null,
        VersionedLinearMemoryBuffer? linearMemory = null,
        BrowserMailbox? brokerMailbox = null,
        BrowserLifecycleSupervisor? supervisor = null,
        bool ownsFile = false,
        SemaphoreSlim? sharedBrokerSlotGate = null)
        : this(
            file,
            pageSize,
            frameCount,
            maximumPageNumber,
            maximumFileExtent,
            scanAllowance,
            maxWaitersPerLoad,
            spill,
            codec,
            locks,
            memoryBudget,
            linearMemory,
            brokerMailbox,
            supervisor,
            ownsFile,
            initialBudgetReservation: null,
            sharedBrokerSlotGate: sharedBrokerSlotGate)
    {
    }

    private BrowserReadCacheSession(
        BrowserPositionedFile file,
        int pageSize,
        int frameCount,
        ulong maximumPageNumber,
        ulong maximumFileExtent,
        int? scanAllowance,
        int maxWaitersPerLoad,
        ISpillStore? spill,
        IPageCodec? codec,
        LocalLockManager? locks,
        BrowserMemoryBudget? memoryBudget,
        VersionedLinearMemoryBuffer? linearMemory,
        BrowserMailbox? brokerMailbox,
        BrowserLifecycleSupervisor? supervisor,
        bool ownsFile,
        BrowserMemoryReservation? initialBudgetReservation,
        SemaphoreSlim? sharedBrokerSlotGate)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 512);
        ArgumentOutOfRangeException.ThrowIfLessThan(frameCount, 1);

        File = file;
        MemoryBudget = memoryBudget;
        LinearMemory = linearMemory;
        _ownsFile = ownsFile;
        _initialBudgetReservation = initialBudgetReservation;

        Crossings = new BrowserStorageCrossingCounters(file.VerificationOrigin);
        Source = new BrowserPageSource(
            file,
            checked((uint)pageSize),
            maximumPageNumber,
            maximumFileExtent,
            Crossings,
            memoryBudget,
            linearMemory,
            brokerMailbox,
            supervisor,
            sharedBrokerSlotGate);

        Cache = new PageCache(
            Source,
            file.Incarnation,
            pageSize,
            frameCount,
            scanAllowance: scanAllowance,
            maxWaitersPerLoad: maxWaitersPerLoad,
            spill: spill,
            codec: codec,
            locks: locks)
        {
            Identity = Source.Identity,
        };
    }

    /// <summary>
    /// Budget-checked session factory (II-14 §10, T-PLAT-16): reserves the cache's linear frame-pool bytes and any
    /// broker mailbox arena host bytes atomically in <paramref name="memoryBudget"/> BEFORE allocating <see cref="PageCache"/>.
    /// Refuses explicitly with zero leaked reservations if joint pressure exceeds budget.
    /// </summary>
    public static BrowserReadCacheCreationResult TryCreateWithBudget(
        BrowserPositionedFile file,
        int pageSize,
        int frameCount,
        BrowserMemoryBudget memoryBudget,
        ulong maximumPageNumber = 0xFF_FFFFUL,
        ulong maximumFileExtent = BrowserReceiptTranslator.DefaultFormatExtentLimit,
        int? scanAllowance = null,
        int maxWaitersPerLoad = 64,
        ISpillStore? spill = null,
        IPageCodec? codec = null,
        LocalLockManager? locks = null,
        VersionedLinearMemoryBuffer? linearMemory = null,
        BrowserMailbox? brokerMailbox = null,
        BrowserLifecycleSupervisor? supervisor = null,
        bool ownsFile = false,
        SemaphoreSlim? sharedBrokerSlotGate = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(memoryBudget);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 512);
        ArgumentOutOfRangeException.ThrowIfLessThan(frameCount, 1);

        BrowserMemoryReservationResult res = memoryBudget.TryReserveReadCacheFootprint(
            frameCount,
            pageSize,
            brokerMailbox,
            $"BrowserReadCacheSession({file.Session.Binding.CanonicalEntryKey})");

        if (!res.Admitted)
        {
            return new BrowserReadCacheCreationResult(false, null, res.RefusalReason, res.Detail);
        }

        try
        {
            BrowserReadCacheSession session = new(
                file,
                pageSize,
                frameCount,
                maximumPageNumber,
                maximumFileExtent,
                scanAllowance,
                maxWaitersPerLoad,
                spill,
                codec,
                locks,
                memoryBudget,
                linearMemory,
                brokerMailbox,
                supervisor,
                ownsFile,
                res.Reservation,
                sharedBrokerSlotGate);
            return new BrowserReadCacheCreationResult(true, session, null, "Admitted browser read-cache session within joint memory budget.");
        }
        catch
        {
            res.Reservation?.Dispose();
            throw;
        }
    }

    public BrowserPositionedFile File { get; }

    public BrowserPageSource Source { get; }

    public PageCache Cache { get; }

    public BrowserStorageCrossingCounters Crossings { get; }

    public BrowserMemoryBudget? MemoryBudget { get; }

    public VersionedLinearMemoryBuffer? LinearMemory { get; }

    public BrowserVerificationOrigin VerificationOrigin => File.VerificationOrigin;

    public bool IsObservedBrowserRuntime => File.IsObservedBrowserRuntime;

    public bool IsClosed => Cache.IsClosed || Volatile.Read(ref _disposed) != 0;

    /// <summary>Pin the current image of <paramref name="pageNumber"/> through the shared <see cref="PageCache"/>.</summary>
    public PinResult Pin(ulong pageNumber, AdmissionClass admission = AdmissionClass.ReuseCandidate, CancellationToken cancellation = default)
    {
        if (File.Session.IsRevoked || File.Session.IsClosed || File.Session.IsClosing)
        {
            Cache.Close();
            return new PinResult(
                null,
                PinFailureKind.SessionClosed,
                File.Session.IsRevoked
                    ? $"Browser session revoked ({File.Session.RevocationReason ?? "SessionRevoked"})."
                    : "Browser session is closing or closed.");
        }

        return Cache.Pin(pageNumber, admission, cancellation);
    }

    /// <summary>Pin a specific <see cref="ImageId"/> through the shared <see cref="PageCache"/>.</summary>
    public PinResult Pin(ImageId target, AdmissionClass admission = AdmissionClass.ReuseCandidate, CancellationToken cancellation = default)
    {
        if (File.Session.IsRevoked || File.Session.IsClosed || File.Session.IsClosing)
        {
            Cache.Close();
            return new PinResult(
                null,
                PinFailureKind.SessionClosed,
                File.Session.IsRevoked
                    ? $"Browser session revoked ({File.Session.RevocationReason ?? "SessionRevoked"})."
                    : "Browser session is closing or closed.");
        }

        return Cache.Pin(target, admission, cancellation);
    }

    /// <summary>Register a read view (<c>VIEW-ADMIT</c>, II-09 §12) over this browser-backed <see cref="PageCache"/>.</summary>
    public ViewResult RegisterView(PublicationAttempt? within = null, CancellationToken cancellation = default)
    {
        if (File.Session.IsRevoked || File.Session.IsClosed || File.Session.IsClosing || File.Session.Lease is { IsHeld: false })
        {
            if (File.Session.IsRevoked || File.Session.IsClosed || File.Session.IsClosing)
            {
                Cache.Close();
            }
            return new ViewResult(
                null,
                ViewFailureKind.SessionClosed,
                "Cannot register a ReadView on a closing, closed, revoked, or lease-released browser session.");
        }

        return Cache.RegisterView(within, cancellation);
    }

    /// <summary>
    /// Decode a pinned page into a separate owned buffer via <see cref="PageCache.Decode"/> (never in-place),
    /// transiently charging <see cref="BrowserLinearMemoryCategory.CodecWorkspace"/> when a <see cref="BrowserMemoryBudget"/>
    /// is attached and the page codec transforms this page (II-03 §1.2, II-14 §10).
    /// </summary>
    public bool TryDecode(PagePin pin, Span<byte> decoded, out string? refusalReason)
    {
        ArgumentNullException.ThrowIfNull(pin);

        BrowserMemoryReservation? codecWorkspace = null;
        if (MemoryBudget is not null && Cache.Codec.Transforms(pin.Image.Page.PageNumber))
        {
            BrowserMemoryReservationResult res = MemoryBudget.TryReserveLinear(
                BrowserLinearMemoryCategory.CodecWorkspace,
                Cache.PageSize,
                $"Decode.Page{pin.Image.Page.PageNumber}");
            if (!res.Admitted)
            {
                refusalReason = res.RefusalReason;
                return false;
            }
            codecWorkspace = res.Reservation;
        }

        try
        {
            Cache.Decode(pin, decoded);
            refusalReason = null;
            return true;
        }
        finally
        {
            codecWorkspace?.Dispose();
        }
    }

    /// <summary>Create a <see cref="PageHold"/> bound to this session's <see cref="PageCache"/> for zero-repin row loops.</summary>
    public PageHold CreatePageHold() => new(Cache);

    /// <summary>Capture a unified snapshot of cache hits, storage crossings, mailbox bytes, queue occupancy, and memory peaks (II-14 §12).</summary>
    public BrowserStorageCrossingSnapshot SnapshotMetrics() =>
        Crossings.Snapshot(Cache.Counters, MemoryBudget?.Snapshot());

    /// <summary>Update broker mailbox/supervisor/slot-gate context on the underlying <see cref="BrowserPageSource"/> after quiescent route migration (<c>II-14 §5</c>).</summary>
    public void UpdateBrokerContext(
        BrowserMailbox? brokerMailbox,
        BrowserLifecycleSupervisor? supervisor,
        SemaphoreSlim? sharedBrokerSlotGate = null) =>
        Source.UpdateBrokerContext(brokerMailbox, supervisor, sharedBrokerSlotGate);

    /// <summary>Close cache admission so in-flight loads settle without publishing (T-PAGER-09/15).</summary>
    public void Close()
    {
        Cache.Close();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Cache.Close();
            _initialBudgetReservation?.Dispose();
            if (_ownsFile)
            {
                File.Dispose();
            }
            Source.Dispose();
        }
    }
}
